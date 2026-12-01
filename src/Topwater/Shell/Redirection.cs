// Copyright (c) Grant Miller. Licensed under the MIT License.

// The shell's redirections, file descriptors and output writers. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

public sealed partial class Shell
{
    // ---------- writers ----------

    /// <summary>
    /// Buffers a command's output (a pipeline stage, <c>$(...)</c>, or the call's standard output). Writing past the string limit
    /// stops the call.
    /// </summary>
    internal class CappedWriter(Shell shell, long? limit = null) : StringWriter
    {
        private readonly long _limit = limit ?? shell.Options.MaxStringBytes;
        protected Shell Owner => shell; // Lets subclasses reach the shell without capturing it a second time.
        /// <summary>
        /// The join of the labels of the commands that wrote here (Labels.cs).
        /// </summary>
        public Taint Label { get; set; }
        protected virtual void Full() => throw shell.TooLarge("output", "write to a file in smaller pieces or filter earlier in the pipeline");
        private void Check(long adding)
        {
            if (shell.Labels is { Active: true } labels)
            {
                this.Label = this.Label.Join(labels.Current);
            }

            if (this.GetStringBuilder().Length + adding > this._limit)
            {
                this.Full();
            }
        }
        public override void Write(char value) { this.Check(1); base.Write(value); }
        public override void Write(string? value) { this.Check(value?.Length ?? 0); base.Write(value); }
        public override void Write(char[] buffer, int index, int count) { this.Check(count); base.Write(buffer, index, count); }
        public override void Write(ReadOnlySpan<char> buffer) { this.Check(buffer.Length); base.Write(buffer); }
        public override void Write(StringBuilder? value) { this.Check(value?.Length ?? 0); base.Write(value); }
        public override void WriteLine(ReadOnlySpan<char> buffer) { this.Check(buffer.Length + this.CoreNewLine.Length); base.WriteLine(buffer); }
        public override void WriteLine(StringBuilder? value) { this.Check((value?.Length ?? 0) + this.CoreNewLine.Length); base.WriteLine(value); }
    }

    /// <summary>
    /// The file a redirect writes to. It is buffered but written through every megabyte, so the file system's cap, not the string
    /// limit, bounds it.
    /// </summary>
    private sealed class FileSink(Shell shell, string path) : CappedWriter(shell, 1 << 20)
    {
        public string Path { get; } = path;

        protected override void Full()
        {
            var text = this.ToString();
            this.GetStringBuilder().Clear(); // Dropped even when the disk is full, so a loop writing to a full disk doesn't grow the buffer.
            this.Append(text);
        }

        public override void Write(string? value)
        {
            if (value is not { Length: >= 1 << 20 }) { base.Write(value); return; }
            this.Full(); // A big write (such as cat of a big file) goes straight to the file instead of through the buffer.
            if (this.Owner.Labels is { Active: true } labels)
            {
                this.Label = this.Label.Join(labels.Current);
            }

            this.Append(value);
        }

        /// <summary>
        /// Writes what is buffered to the file, when the command and its redirections end.
        /// </summary>
        public void Commit() => this.Append(this.ToString());

        // The text carries the label of the commands that wrote it, which may be gone by the time it reaches the file.
        private void Append(string text)
        {
            using (this.Owner.Labels?.As(this.Label))
            {
                this.Owner.Fs.AppendAllText(this.Path, text);
            }
        }
    }

    /// <summary>
    /// The write end of a pipe between two pipeline stages (see <see cref="Pipe"/>).
    /// </summary>
    private sealed class PipeWriter(Pipe pipe) : TextWriter
    {
        public Pipe Pipe => pipe;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => pipe.Write([value]);
        public override void Write(string? value) => this.Write(value.AsSpan());
        public override void Write(char[] buffer, int index, int count) => this.Write(buffer.AsSpan(index, count));
        public override void Write(ReadOnlySpan<char> buffer)
        {
            if (buffer.Length > 0)
            {
                pipe.Write(buffer);
            }
        }

        public override Task WriteAsync(string? value) => pipe.WriteAsync(value ?? "");
        public override Task FlushAsync() => pipe.DrainAsync();
    }

    /// <summary>
    /// Waits, if <paramref name="writer"/> is a pipe that is full, until its reader has taken some; a long-running command
    /// calls it between pieces of output so it never holds more than a pipe's worth (see <see cref="Pipe"/>).
    /// </summary>
    internal static Task YieldAsync(TextWriter writer)
    {
        while (writer is SwitchWriter sw)
        {
            writer = sw.Target;
        }

        return writer is PipeWriter p ? p.Pipe.DrainAsync() : Task.CompletedTask;
    }

    /// <summary>
    /// A file opened by <c>exec &gt;file</c>. It is written through, so later commands in the same call can read it.
    /// </summary>
    private sealed class FileAppender(VirtualFileSystem fs, string path) : TextWriter
    {
        public override Encoding Encoding => Encoding.UTF8;
        public override Task FlushAsync() => Task.CompletedTask;
        public override void Write(char value) => fs.AppendAllText(path, value.ToString());
        public override void Write(string? value)
        {
            if (!string.IsNullOrEmpty(value))
            {
                fs.AppendAllText(path, value);
            }
        }
        public override void Write(char[] buffer, int index, int count) => this.Write(new string(buffer, index, count));
    }

    /// <summary>
    /// A shell's standard output or standard error as <c>exec</c> sees it. What it points at can be changed for the rest of the shell.
    /// </summary>
    internal sealed class SwitchWriter(TextWriter target) : TextWriter
    {
        public TextWriter Target { get; set; } = target;
        public override Encoding Encoding => Encoding.UTF8;
        public override void Write(char value) => this.Target.Write(value);
        public override void Write(string? value) => this.Target.Write(value);
        public override void Write(char[] buffer, int index, int count) => this.Target.Write(buffer, index, count);
        public override Task WriteAsync(string? value) => this.Target.WriteAsync(value);
        public override Task FlushAsync() => this.Target.FlushAsync();
    }

    // ---------- redirections ----------

    private async Task<Io?> ApplyRedirectsAsync(List<Redirect> redirects, Io io, List<FileSink> sinks, CancellationToken ct)
    {
        List<StdinBuffer> read = []; // Files that < opened here: bash reads them only after every redirect has been set up.
        foreach (var r in redirects)
        {
            try
            {
                switch (r.Op)
                {
                    case "<<" or "<<<" or "<":
                        var input = await this.OpenInputAsync(r, io, ct).ConfigureAwait(false);
                        read.Add(input);
                        io = r.Fd >= 3 ? io with { Fds = new(io.Fds ?? []) { [r.Fd] = input } } : io with { Stdin = input };
                        break;
                    case ">&" or "<&":
                        var target = await this.ExpandSingleAsync(r.Target!, io, ct).ConfigureAwait(false);
                        object dup = target == "-" ? (r.Op == "<&" ? new StdinBuffer("") : TextWriter.Null)
                            : int.TryParse(target, out var n) && this.Descriptor(n, io) is { } d ? d
                            : throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.RedirectFailed, ("target", target), ("reason", int.TryParse(target, out _) ? CommandSpec.Errno.EBADF : CommandSpec.Diagnostics.AmbiguousRedirect)));
                        io = WithFd(io, r.Fd, dup);
                        break;
                    default: // Covers >, >>, >|, &> and &>>.
                        var w = await this.OpenOutputAsync(r, io, ct, path =>
                        {
                            if (!r.Op.EndsWith(">>"))
                            {
                                // Truncated, so `cat < f > f` reads nothing, as in bash.
                                foreach (var b in read.Where(b => b.Path == path))
                                {
                                    b.Reset("");
                                }
                            }

                            var sink = new FileSink(this, path);
                            sinks.Add(sink);
                            return sink;
                        }).ConfigureAwait(false);
                        io = r.Op.StartsWith('&') ? io with { Out = w, Err = w } : WithFd(io, r.Fd, w);
                        break;
                }
            }
            catch (ShellException e)
            {
                io.Err.WriteLine($"{this.ErrPrefix}{e.Message}");
                return null;
            }
        }
        return io;
    }

    /// <summary>
    /// Bash starts every pipeline stage at once, so a later stage's <c>&gt;</c> empties its file before an earlier stage reads it
    /// (<c>sort &lt; f | uniq &gt; f</c> leaves f empty). Stages run in turn here, so those files are emptied first.
    /// shortcut: Only targets written out literally, and not with mounts; expand others ahead if they matter.
    /// </summary>
    private void TruncateAhead(IReadOnlyList<Command> commands)
    {
        if (this._mounts.Items.Count > 0)
        {
            return;
        }

        foreach (var r in commands.Skip(1).SelectMany(c => c.Redirects))
        {
            if (r.Op is not (">" or ">|" or "&>") || r.FdVariable is not null
                || !r.Target!.Parts.All(p => p is LiteralPart l && (l.Quoted || l.Text.IndexOfAny(['~', '*', '?', '[', '{']) < 0)))
            {
                continue;
            }

            var path = this.ResolvePath(string.Concat(r.Target.Parts.Select(p => ((LiteralPart)p).Text)));
            if (!path.StartsWith("/dev/", StringComparison.Ordinal) && this.Fs.IsFile(path) && !(this.Noclobber && r.Op != ">|"))
            {
                try
                {
                    using (this.Labels?.As(this.Labels.Floor))
                    {
                        this.Fs.WriteAllText(path, "");
                    }
                }
                catch (ShellException)
                {
                    // The stage reports it when it opens the file itself.
                }
            }
        }
    }

    private async Task<StdinBuffer> OpenInputAsync(Redirect r, Io io, CancellationToken ct)
    {
        var input = r.Op switch
        {
            "<<" => new StdinBuffer(await this.ExpandSingleAsync(r.Here!.Body, io, ct).ConfigureAwait(false)),
            "<<<" => new StdinBuffer(await this.ExpandSingleAsync(r.Target!, io, ct).ConfigureAwait(false) + "\n"),
            _ => await this.ReadRedirectAsync(r, io, ct).ConfigureAwait(false),
        };
        if (this.Labels is { } labels)
        {
            input.Label = labels.Current; // What was read (a file, or an expansion) has joined the command's label.
        }

        return input;
    }

    private async Task<StdinBuffer> ReadRedirectAsync(Redirect r, Io io, CancellationToken ct)
    {
        var target = await this.ExpandSingleAsync(r.Target!, io, ct).ConfigureAwait(false);
        if (this._mounts.Items.Count > 0)
        {
            await this._mounts.BeforeAsync("<", [], io.Err, target).ConfigureAwait(false);
        }

        var path = this.ResolvePath(target);
        try { return new StdinBuffer(this.Fs.ReadPipeText(path)) { Path = path }; }
        catch (ShellException e) { throw new ShellException($"{target}: {e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]}"); }
    }

    /// <summary>
    /// Opens the writer for <c>&gt;</c>, <c>&gt;&gt;</c>, <c>&gt;|</c>, <c>&amp;&gt;</c> or <c>&amp;&gt;&gt;</c>: /dev/null,
    /// /dev/stdout, /dev/stderr, or a file made by <paramref name="open"/>.
    /// </summary>
    private async Task<TextWriter> OpenOutputAsync(Redirect r, Io io, CancellationToken ct, Func<string, TextWriter> open)
    {
        var target = await this.ExpandSingleAsync(r.Target!, io, ct).ConfigureAwait(false);
        var path = this.ResolvePath(target);
        if (path == "/dev/null")
        {
            return TextWriter.Null;
        }

        if (path is "/dev/stderr" or "/dev/stdout")
        {
            return path == "/dev/stderr" ? io.Err : io.Out;
        }

        if (path.StartsWith("/dev/fd/") && int.TryParse(path[8..], out var fd) && this.Descriptor(fd, io) is TextWriter fw)
        {
            return fw;
        }

        if (this.Fs.IsDirectory(path))
        {
            throw new ShellException($"{target}: Is a directory");
        }

        if (this.Noclobber && r.Op is ">" or "&>" && this.Fs.IsFile(path))
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.Noclobber, ("target", target)));
        }

        if (this._mounts.Items.Count > 0)
        {
            await this._mounts.BeforeAsync(r.Op.EndsWith(">>") ? ">>" : ">", [], io.Err, target).ConfigureAwait(false);
        }

        try
        {
            // The name comes from the command text, so the new entry carries only the floor, not what the command read.
            using (this.Labels?.As(this.Labels.Floor))
            {
                if (!r.Op.EndsWith(">>") || !this.Fs.Exists(path))
                {
                    this.Fs.WriteAllText(path, "");
                }
            }
        } // Truncate on open, as bash does.
        catch (ShellException e) { throw new ShellException($"{target}: {e.Message[(e.Message.LastIndexOf(": ", StringComparison.Ordinal) + 2)..]}"); }
        return open(path);
    }

    /// <summary>
    /// Gets what file descriptor <paramref name="n"/> refers to: a <see cref="StdinBuffer"/> for 0, writers for 1 and 2, and for 3 or
    /// more whatever <c>exec</c> or this command opened. Returns <see langword="null"/> when the descriptor is closed.
    /// </summary>
    private object? Descriptor(int n, Io io) => n switch
    {
        0 => io.Stdin,
        1 => io.Out,
        2 => io.Err,
        _ => io.Fds?.GetValueOrDefault(n) ?? this.Fds.GetValueOrDefault(n),
    };

    /// <summary>
    /// Runs <c>exec</c> with only redirections, which then last for the rest of the shell.
    /// </summary>
    /// <remarks>
    /// <para>
    /// File descriptors 1 and 2 are retargeted through the <see cref="SwitchWriter"/> that each shell or subshell starts with. Files
    /// opened this way are written through as text arrives.
    /// </para>
    /// <para>
    /// shortcut: Inside a command that has its own redirections (<c>{ exec &gt;f; } 2&gt;x</c>), the change is ignored.
    /// </para>
    /// </remarks>
    private async Task<int> ExecRedirectsAsync(List<Redirect> redirects, Io io, CancellationToken ct)
    {
        foreach (var r in redirects)
        {
            try
            {
                object? target;
                if (r.Op is "<<" or "<<<" or "<")
                {
                    target = await this.OpenInputAsync(r, io, ct).ConfigureAwait(false);
                }
                else if (r.Op is ">&" or "<&")
                {
                    var t = await this.ExpandSingleAsync(r.Target!, io, ct).ConfigureAwait(false);
                    target = t == "-" ? null : int.TryParse(t, out var n) && this.Descriptor(n, io) is { } d ? (d is SwitchWriter sw ? sw.Target : d)
                        : throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.RedirectFailed, ("target", t), ("reason", CommandSpec.Errno.EBADF)));
                }
                else
                {
                    target = await this.OpenOutputAsync(r, io, ct, path => new FileAppender(this.Fs, path)).ConfigureAwait(false);
                }

                int named = r.FdVariable == null ? r.Fd
                    : target == null ? (int.TryParse(this.GetVariable(r.FdVariable), out var open) ? open : -1) // {fd}>&- closes the descriptor the variable names.
                    : Enumerable.Range(10, 100).First(n => !this.Fds.ContainsKey(n));
                if (r.FdVariable != null && target != null)
                {
                    this.SetVar(r.FdVariable, named.ToString(CultureInfo.InvariantCulture));
                }

                foreach (var fd in r.Op.StartsWith('&') ? [1, 2] : new[] { named })
                {
                    if (fd < 0)
                    {
                        continue;
                    }

                    if (fd == 0)
                    {
                        io.Stdin.Reset(target is StdinBuffer sb ? sb.ReadAll() : "", (target as StdinBuffer)?.Label ?? default);
                    }
                    else if (fd <= 2)
                    {
                        if ((fd == 1 ? io.Out : io.Err) is SwitchWriter sw)
                        {
                            sw.Target = target as TextWriter ?? TextWriter.Null;
                        }
                    }
                    else if (target == null)
                    {
                        this.Fds.Remove(fd);
                    }
                    else
                    {
                        this.Fds[fd] = target;
                    }
                }
            }
            catch (ShellException e)
            {
                io.Err.WriteLine($"{this.ErrPrefix}{e.Message}");
                return 1;
            }
        }
        return 0;
    }

    /// <summary>
    /// Gets the input that <c>exec N&lt;file</c> opened on descriptor <paramref name="fd"/>, for <c>read -u N</c> and
    /// <c>mapfile -u N</c>, or <see langword="null"/> when there is none.
    /// </summary>
    internal StdinBuffer? InputFd(int fd) => this.Fds.GetValueOrDefault(fd) as StdinBuffer;

    private static Io WithFd(Io io, int fd, object target) => fd switch
    {
        0 => target is StdinBuffer sb ? io with { Stdin = sb } : io,
        1 => target is TextWriter w ? io with { Out = w } : io,
        2 => target is TextWriter w ? io with { Err = w } : io,
        _ => io with { Fds = new(io.Fds ?? []) { [fd] = target } },
    };
}
