// Copyright (c) Grant Miller. Licensed under the MIT License.

// The Shell members for options, scalar variables and their attributes, and arrays. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

public sealed partial class Shell
{
    // ---------- options ----------

    /// <summary>
    /// Returns whether the variable or element is set, for <c>[[ -v name ]]</c> and <c>[[ -v a[k] ]]</c>.
    /// </summary>
    internal bool IsVariableSet(string expr)
    {
        if (ArrayRef(expr) is { Keys: false, Tail: "" } r)
        {
            return r.Sub is "@" or "*" ? this.GetArray(r.Name) is { Items.Count: > 0 } : this.GetElement(r.Name, r.Sub) != null;
        }

        return Parser.IsName(expr) || expr.All(char.IsDigit) ? this.IsSet(expr) : false;
    }

    /// <summary>
    /// Gets the <c>set -o</c> options this shell has, and whether each is on.
    /// </summary>
    internal IEnumerable<(string Name, bool On)> OptionList => [
        ("allexport", false), ("braceexpand", true), ("emacs", false), ("errexit", this.Errexit), ("errtrace", false), ("functrace", false),
        ("hashall", true), ("histexpand", false), ("history", false), ("ignoreeof", false), ("interactive-comments", true), ("keyword", false),
        ("monitor", false), ("noclobber", this.Noclobber), ("noexec", false), ("noglob", this.Noglob), ("nolog", false), ("notify", false),
        ("nounset", this.Nounset), ("onecmd", false), ("physical", false), ("pipefail", this.Pipefail), ("posix", false), ("privileged", false),
        ("verbose", false), ("vi", false), ("xtrace", this.Xtrace)];

    /// <summary>
    /// Turns an option on or off, for <c>set -o NAME</c> and <c>set +o NAME</c>. Returns <see langword="false"/> for an unknown name.
    /// </summary>
    internal bool SetOption(string name, bool on)
    {
        switch (name)
        {
            case "errexit": this.Errexit = on; return true;
            case "nounset": this.Nounset = on; return true;
            case "pipefail": this.Pipefail = on; return true;
            case "xtrace": this.Xtrace = on; return true;
            case "noglob": this.Noglob = on; return true;
            case "noclobber": this.Noclobber = on; return true;
            default: return this.OptionList.Any(o => o.Name == name); // Accepted, but it has no effect here.
        }
    }

    /// <summary>
    /// Declares a local variable, for <c>local NAME[=VALUE]</c>. It remembers the outer value and attributes, so that they are
    /// restored when the function returns.
    /// </summary>
    internal void DeclareLocal(string name, string? value)
    {
        if (this._state.Locals.Count == 0)
        {
            throw new ShellException(CommandSpec.Diagnostics.OnlyInFunction);
        }

        if (this._state.Locals.Peek().TryAdd(name, (this.Environment.TryGetValue(name, out var old) ? old : null, this.VarAttrs.GetValueOrDefault(name))))
        {
            this.VarAttrs.Remove(name);
            this.StageHides(this._state.Locals.Count, name);
        }

        this.MarkShellVariable(name);
        this.Environment[name] = value ?? "";
    }

    /// <summary>
    /// Runs <paramref name="write"/> on the global <paramref name="name"/>, for <c>declare -g</c>: when a function's local
    /// hides it, the global's value is the one that local saved, so it is put in place for the write and saved back after.
    /// </summary>
    internal async Task AtGlobalScopeAsync(string name, Func<Task> write)
    {
        int depth = 0, d = this._state.Locals.Count;
        Dictionary<string, (string? Value, string? Attrs)>? frame = null;
        Dictionary<string, ShellArray?>? arrays = null;
        foreach (var (f, a) in this._state.Locals.Zip(this._state.LocalArrays))
        {
            if (f.ContainsKey(name) || a.ContainsKey(name))
            {
                (depth, frame, arrays) = (d, f, a); // The outermost local is the one that saved the global.
            }

            d--;
        }

        if (frame == null || arrays == null)
        {
            await write().ConfigureAwait(false);
            return;
        }

        var visible = (Value: this.Environment.GetValueOrDefault(name), Array: this.Arrays.GetValueOrDefault(name), Attrs: this.VarAttrs.GetValueOrDefault(name));
        (string? Value, string? Attrs) global = frame.TryGetValue(name, out var saved) ? saved : (this.Environment.GetValueOrDefault(name), this.VarAttrs.GetValueOrDefault(name));
        var globalArray = arrays.TryGetValue(name, out var savedArray) ? savedArray : null;
        var hidden = this.StageSwapIn(depth, name);
        Put(global.Value, globalArray, global.Attrs);
        try { await write().ConfigureAwait(false); }
        finally
        {
            if (frame.ContainsKey(name) || !arrays.ContainsKey(name))
            {
                frame[name] = (this.Environment.GetValueOrDefault(name), this.VarAttrs.GetValueOrDefault(name));
            }

            if (arrays.ContainsKey(name) || this.Arrays.ContainsKey(name))
            {
                arrays[name] = this.Arrays.GetValueOrDefault(name);
            }

            this.StageSwapOut(depth, name, hidden);
            Put(visible.Value, visible.Array, visible.Attrs);
        }

        void Put(string? value, ShellArray? array, string? attrs)
        {
            if (value == null) { this.Environment.Remove(name); } else { this.Environment[name] = value; }
            if (array == null) { this.Arrays.Remove(name); } else { this.Arrays[name] = array; }
            if (attrs == null) { this.VarAttrs.Remove(name); } else { this.VarAttrs[name] = attrs; }
        }
    }

    internal void AtGlobalScope(string name, Action write) =>
        this.AtGlobalScopeAsync(name, () => { write(); return Task.CompletedTask; }).GetAwaiter().GetResult();

    /// <summary>
    /// Gets the single-letter options that are on, for <c>$-</c>.
    /// </summary>
    private string OptionFlags => (this.Errexit ? "e" : "") + (this.Noglob ? "f" : "") + "h" + (this.Nounset ? "u" : "") + (this.Xtrace ? "x" : "") + "B" + (this.Noclobber ? "C" : "") + "c";

    // ---------- scalars ----------

    internal bool HasAttr(string name, char attr) => this.VarAttrs.Count > 0 && this.VarAttrs.TryGetValue(name, out var f) && f.Contains(attr);

    /// <summary>
    /// Returns whether a child bash (<c>bash -c</c> or a script) sees the variable: it was declared with <c>-x</c>, or the host
    /// put it in <see cref="Environment"/>.
    /// </summary>
    internal bool IsExported(string name) => this.HasAttr(name, 'x') || this.Environment.ContainsKey(name) && !this._state.Unexported.Contains(name);

    /// <summary>
    /// Records that the shell, not the host, is about to create <paramref name="name"/>, so that it is not exported until
    /// <c>export</c>.
    /// </summary>
    internal void MarkShellVariable(string name)
    {
        if (!this.Environment.ContainsKey(name))
        {
            this._state.Unexported.Add(name);
        }
    }

    internal void Unexport(string name)
    {
        this.SetAttrs(name, "", "x");
        this._state.Unexported.Add(name);
    }

    internal void SetAttrs(string name, string on, string off = "")
    {
        var f = this.VarAttrs.GetValueOrDefault(name, "");
        if (on.Contains('l'))
        {
            f = f.Replace("u", "");
        }

        if (on.Contains('u'))
        {
            f = f.Replace("l", "");
        }

        foreach (var c in on)
        {
            if (!f.Contains(c))
            {
                f += c;
            }
        }

        foreach (var c in off)
        {
            f = f.Replace(c.ToString(), "");
        }

        if (f.Length == 0)
        {
            this.VarAttrs.Remove(name);
        }
        else
        {
            this.VarAttrs[name] = f;
        }
    }

    /// <summary>
    /// Follows namerefs (<c>declare -n ref=name</c>) to the variable they stand for.
    /// </summary>
    internal string Resolve(string name)
    {
        for (int i = 0; i < 10 && this.HasAttr(name, 'n') && this.Environment.TryGetValue(name, out var target) && target.Length > 0; i++)
        {
            name = target;
        }

        return name;
    }

    /// <summary>
    /// Assigns a variable the way bash does: through namerefs, refusing readonly ones, and applying <c>-i</c> (arithmetic),
    /// <c>-l</c> and <c>-u</c>. <c>name[sub]</c> sets an element, and a plain assignment to an array sets element 0.
    /// </summary>
    internal void SetVar(string name, string value, bool append = false)
    {
        name = this.Resolve(name);
        if (ArrayRef(name) is { Keys: false, Tail: "" } r && r.Sub is not ("@" or "*"))
        {
            this.CheckWritable(r.Name);
            this.SetElement(r.Name, r.Sub, this.Converted(this.Resolve(r.Name), value, append ? this.GetElement(r.Name, r.Sub) : null));
            return;
        }
        if (!Parser.IsName(name))
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.NotValidIdentifier, ("name", name)));
        }

        this.CheckWritable(name);
        if (name == "SECONDS" && long.TryParse(value, out var seconds)) { this._secondsBase = this.Now.AddSeconds(-seconds); return; }
        if (name == "RANDOM") { this._random = (ulong)(long.TryParse(value, out var seed) ? seed : 0); return; }
        if (name == "PATH")
        {
            this.Hashed.Clear(); // Even when it is set to the same value.
        }

        var array = this.Arrays.ContainsKey(name);
        value = this.Converted(name, value, !append ? null : array ? this.GetElement(name, "0") : this.Environment.GetValueOrDefault(name));
        if (array)
        {
            this.SetElement(name, "0", value);
        }
        else
        {
            this.ChargeVariable(name, value.Length, this.Environment.GetValueOrDefault(name)?.Length ?? 0);
            this.MarkShellVariable(name);
            this.Environment[name] = value;
        }
    }

    private string Converted(string name, string value, string? old)
    {
        if (this.VarAttrs.Count == 0 || !this.VarAttrs.TryGetValue(name, out var f))
        {
            return old + value;
        }

        if (f.Contains('i'))
        {
            return (Arith.Eval(this, value) + (old is { Length: > 0 } ? Arith.Eval(this, old) : 0)).ToString(CultureInfo.InvariantCulture);
        }

        value = old + value;
        return f.Contains('l') ? value.ToLowerInvariant() : f.Contains('u') ? value.ToUpperInvariant() : value;
    }

    private void CheckWritable(string name)
    {
        if (this.HasAttr(name, 'r'))
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.ReadonlyVariable, ("name", name)));
        }
    }

    private static readonly string[] s_bashVersInfo = ["5", "2", "21", "1", "release", "x86_64-pc-linux-gnu"];

    /// <summary>
    /// Returns <paramref name="value"/>, an exit status, after raising the call floor by its label (docs/labels.md).
    /// </summary>
    private T StatusRead<T>(T value)
    {
        this.Labels?.RaiseFloor(this.Labels.Status);
        return value;
    }

    /// <summary>
    /// Raises the call floor by what the running command read, and by <paramref name="input"/>'s label, as <c>read</c>,
    /// <c>mapfile</c> and <c>source</c> turn it into shell state (docs/labels.md).
    /// </summary>
    internal void InputToState(StdinBuffer? input)
    {
        if (this.Labels is { } labels)
        {
            labels.RaiseFloor(input is null ? labels.Current : labels.Current.Join(input.Label));
        }
    }

    /// <summary>
    /// Gets the array called <paramref name="name"/>, following namerefs, including the shell's own FUNCNAME, PIPESTATUS and
    /// BASH_VERSINFO.
    /// </summary>
    internal ShellArray? GetArray(string name)
    {
        name = this.Resolve(name);
        if (this.Arrays.TryGetValue(name, out var a))
        {
            return a;
        }

        IEnumerable<string>? items = name switch
        {
            "FUNCNAME" when this._state.FuncNames.Count > 0 => Enumerable.Reverse(this._state.FuncNames),
            "BASH_SOURCE" when this._state.Sources.Count > 0 => Enumerable.Reverse(this._state.Sources),
            "PIPESTATUS" => this.StatusRead(this._state.PipeStatus.Select(c => c.ToString(CultureInfo.InvariantCulture))),
            "BASH_VERSINFO" => s_bashVersInfo,
            _ => null,
        };
        if (items == null)
        {
            return null;
        }

        var built = new ShellArray(false);
        foreach (var item in items)
        {
            built.Set(built.Next.ToString(CultureInfo.InvariantCulture), item);
        }

        return built;
    }

    /// <summary>
    /// Gets a shell variable that bash sets itself. These are not in the environment that <c>env</c> prints.
    /// </summary>
    private string? ShellVariable(string name) => name switch
    {
        "IFS" => this._state.Vars.IfsUnset ? null : " \t\n",
        "OPTIND" => "1",
        "BASH" => "/usr/bin/bash",
        "BASH_VERSION" => "5.2.21(1)-release",
        "UID" or "EUID" => this.Options.User == "root" ? "0" : "1000",
        "PPID" => "4241",
        "BASHPID" => "4242",
        "SHLVL" => "1",
        "OSTYPE" => "linux-gnu",
        "MACHTYPE" => "x86_64-pc-linux-gnu",
        "HOSTTYPE" => "x86_64",
        "LINENO" => this._state.Lineno.ToString(CultureInfo.InvariantCulture),
        "SECONDS" => ((long)(this.Now - this._secondsBase).TotalSeconds).ToString(CultureInfo.InvariantCulture),
        "EPOCHSECONDS" => new DateTimeOffset(this.Now).ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        "EPOCHREALTIME" => (new DateTimeOffset(this.Now).ToUnixTimeMilliseconds() / 1000.0).ToString("0.000000", CultureInfo.InvariantCulture),
        _ => null,
    };

    internal string GetVariable(string name)
    {
        if (name.Length > 0 && char.IsDigit(name[0]) && int.TryParse(name, out var n))
        {
            return n == 0 ? this._state.Arg0 : n <= this.Positional.Count ? this.Positional[n - 1] : "";
        }

        return name switch
        {
            "?" => this.StatusRead(this.LastExitCode.ToString(CultureInfo.InvariantCulture)),
            "$" => "4242",
            "!" => this._state.LastBg == 0 ? "" : this._state.LastBg.ToString(CultureInfo.InvariantCulture),
            "#" => this.Positional.Count.ToString(CultureInfo.InvariantCulture),
            "@" => string.Join(' ', this.Positional),
            "*" => string.Join(this.IfsJoiner, this.Positional),
            "-" => this.OptionFlags,
            "_" => this._state.LastArg,
            "PWD" => this._state.Vars.Cwd,
            "RANDOM" => this.NextRandom(32768).ToString(CultureInfo.InvariantCulture),
            _ => this.LookUp(name) ?? "",
        };
    }

    /// <summary>
    /// Gets a named variable's value (element 0 of an array), or <see langword="null"/> when it is unset.
    /// </summary>
    private string? LookUp(string name)
    {
        name = this.Resolve(name);
        if (this.GetArray(name) is { } array)
        {
            return array.Get("0");
        }

        return this.Environment.TryGetValue(name, out var v) ? v : this.ShellVariable(name);
    }

    /// <summary>
    /// Gets the IFS that word splitting uses, which is the default when IFS is unset.
    /// </summary>
    internal string Ifs => this.Environment.GetValueOrDefault("IFS", " \t\n");

    /// <summary>
    /// Gets the separator that <c>"$*"</c> and <c>"${a[*]}"</c> join with: the first character of IFS, or a space when IFS is unset.
    /// </summary>
    private string IfsJoiner => this.Environment.TryGetValue("IFS", out var ifs) ? (ifs.Length > 0 ? ifs[..1] : "") : " ";

    private bool IsSet(string name) =>
        name is "?" or "$" or "#" or "@" or "*" or "-" or "_" or "PWD" or "RANDOM" or "0"
        || (char.IsDigit(name[0]) && int.TryParse(name, out var n) && n <= this.Positional.Count)
        || name == "!" && this._state.LastBg != 0
        || this.LookUp(name) != null;

    // ---------- arrays ----------

    /// <summary>
    /// Gets the array to change. It is created if missing, and copied first if a saved state still shares it.
    /// </summary>
    // A stage that changes an array it forked with works on its own copy (see Writable), which it then holds.
    private void StageCopied(string name, ShellArray? before, ShellArray after)
    {
        if (before != null && !ReferenceEquals(before, after))
        {
            this.StageAdds(name, after.Items.Sum(e => (long)e.Key.Length + e.Value.Length));
        }
    }

    internal ShellArray Writable(string name, bool assoc = false)
    {
        name = this.Resolve(name);
        this.CheckWritable(name);
        if (!this.Arrays.TryGetValue(name, out var a))
        {
            a = new ShellArray(assoc) { Epoch = this._state.Epoch };
            if (this.Environment.Remove(name, out var scalar))
            {
                a.Set("0", scalar); // A plain variable becomes element 0.
            }

            return this.Arrays[name] = a;
        }
        return a.Epoch == this._state.Epoch ? a : this.Arrays[name] = a.Clone(this._state.Epoch);
    }

    /// <summary>
    /// Declares a fresh array, for <c>local arr</c> and <c>declare -A m</c>. A local one is restored to the caller's when the
    /// function returns.
    /// </summary>
    internal void DeclareArray(string name, bool assoc, bool local)
    {
        this.CheckWritable(name);
        if (local && this._state.LocalArrays.Count > 0)
        {
            if (this._state.LocalArrays.Peek().TryAdd(name, this.Arrays.GetValueOrDefault(name)))
            {
                this.StageHides(this._state.LocalArrays.Count, name);
            }
        }
        else if (this.Arrays.TryGetValue(name, out var old) && old.Assoc == assoc)
        {
            return;
        }

        if (local && this._state.Locals.Count > 0)
        {
            this.DeclareLocal(name, null);
        }

        this.Environment.Remove(name);
        this.Arrays[name] = new ShellArray(assoc) { Epoch = this._state.Epoch };
    }

    /// <summary>
    /// Gets the storage key for a subscript: the text itself for an associative array, and its arithmetic value otherwise.
    /// </summary>
    internal string ArrayKey(ShellArray? array, string subscript, string name = "")
    {
        if (array is { Assoc: true })
        {
            return subscript;
        }

        long i;
        try { i = Arith.Eval(this, subscript); }
        catch (ShellException e) when (e is not FatalError) { throw new FatalError(e.Message, 1); }
        if (i < 0)
        {
            i += array?.Next ?? 1;
        }

        return i >= 0 ? i.ToString(CultureInfo.InvariantCulture) : throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.BadArraySubscript, ("name", name)));
    }

    /// <summary>
    /// Gets one element, or <see langword="null"/> if it is unset. A plain variable answers as element 0.
    /// </summary>
    internal string? GetElement(string name, string subscript)
    {
        name = this.Resolve(name);
        if (this.GetArray(name) is { } a)
        {
            return a.Get(this.ArrayKey(a, subscript, name));
        }

        return this.Environment.TryGetValue(name, out var scalar) && this.ArrayKey(null, subscript, name) == "0" ? scalar : null;
    }

    internal void SetElement(string name, string subscript, string value)
    {
        var before = this.Arrays.GetValueOrDefault(name);
        var a = this.Writable(name);
        this.StageCopied(name, before, a);
        var key = this.ArrayKey(a, subscript, name);
        this.ChargeVariable(name, key.Length + value.Length, a.Get(key) is { } old ? key.Length + old.Length : 0, $"{name}[{key}]");
        a.Set(key, value);
    }

    /// <summary>
    /// Unsets a variable or element, for <c>unset NAME</c> and <c>unset 'NAME[sub]'</c>. With <c>-n</c>
    /// (<paramref name="nameref"/>), it unsets a nameref itself, not what the nameref names.
    /// </summary>
    internal void Unset(string target, bool nameref = false)
    {
        if (!nameref)
        {
            target = this.Resolve(target);
        }

        if (ArrayRef(target) is { Keys: false, Tail: "" } r && this.Arrays.ContainsKey(r.Name) && r.Sub is not ("@" or "*"))
        {
            var before = this.Arrays.GetValueOrDefault(r.Name);
            var a = this.Writable(r.Name);
            this.StageCopied(r.Name, before, a);
            var key = this.ArrayKey(a, Unquote(r.Sub), r.Name);
            a.Items.Remove(key);
            this.StageHolds($"{r.Name}[{key}]", 0);
            return;
        }
        var name = ArrayRef(target)?.Name ?? target;
        if (this.HasAttr(name, 'r'))
        {
            throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.CannotUnsetReadonly, ("name", name)));
        }

        this.Environment.Remove(name);
        this.Arrays.Remove(name);
        this.VarAttrs.Remove(name);
        this._state.Unexported.Remove(name);
        this.StageDrops(name);
        if (name == "IFS")
        {
            this._state.Vars.IfsUnset = true;
        }
    }

    /// <summary>
    /// Gets the elements that <c>${name[@]...}</c> stands for (the keys, for <c>${!name[@]}</c>), or <see langword="null"/> if
    /// <paramref name="expr"/> is not a whole-array expansion.
    /// </summary>
    private async Task<List<string>?> ArrayElementsAsync(string expr, Io io, CancellationToken ct, bool quoted = false)
    {
        if (ArrayRef(expr) is not { Sub: "@" or "*" } r)
        {
            return null;
        }

        var a = this.GetArray(r.Name);
        var name = this.Resolve(r.Name);
        List<string> items = a == null ? (this.Environment.TryGetValue(name, out var scalar) ? [r.Keys ? "0" : scalar] : [])
            : r.Keys ? [.. a.Items.Keys] : [.. a.Items.Values];
        if (r.Keys || r.Tail.Length == 0)
        {
            return items;
        }

        if (DefaultOp(r.Tail) is var (op, word))
        {
            // For ${a[@]:-word}, the array as a whole is tested: empty means no elements (or, with ':', nothing but empty text).
            bool missing = items.Count == 0 || op[0] == ':' && string.Join(r.Sub == "*" ? this.IfsJoiner : " ", items).Length == 0;
            if (op.EndsWith('?') && missing)
            {
                throw this.Fatal(io, $"{r.Name}[{r.Sub}]: {(word.Length > 0 ? await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false) : "parameter null or not set")}", 127);
            }

            if (op.EndsWith('=') && missing)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.BadArraySubscript, ("name", $"{r.Name}[{r.Sub}]")));
            }

            if (op.EndsWith('-'))
            {
                return missing ? [await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false)] : items;
            }

            if (op.EndsWith('+'))
            {
                return missing ? [] : [await this.ParamWordAsync(word, quoted, io, ct).ConfigureAwait(false)];
            }

            return items;
        }
        if (r.Tail[0] == ':')
        {
            var spec = r.Tail[1..].Split(':', 2);
            long from = await this.EvalArithAsync(spec[0], io, ct).ConfigureAwait(false);
            long count = spec.Length == 1 ? long.MaxValue : await this.EvalArithAsync(spec[1], io, ct).ConfigureAwait(false);
            if (count < 0)
            {
                throw new ShellException(CommandSpec.Format(CommandSpec.Diagnostics.SubstringNegative, ("expression", spec[1].Trim())));
            }
            // An indexed array is sliced by index, so a sparse array skips its gaps: offsets count from the first index >= from.
            if (a is { Assoc: false } && !r.Keys)
            {
                var keys = a.Items.Keys.Select(long.Parse).ToList();
                if (from < 0)
                {
                    from += keys.Count == 0 ? 0 : keys[^1] + 1;
                }

                if (from < 0)
                {
                    return [];
                }

                int first = keys.FindIndex(k => k >= from);
                return first < 0 ? [] : items.Skip(first).Take((int)Math.Min(count, int.MaxValue)).ToList();
            }
            if (from < 0)
            {
                from += items.Count;
            }

            if (from < 0 || from > items.Count)
            {
                return [];
            }

            return items.Skip((int)from).Take((int)Math.Min(count, int.MaxValue)).ToList();
        }
        // Any other operator applies to each element, as in ${files[@]%.txt} and ${names[@]^^}.
        var result = new List<string>();
        foreach (var item in items)
        {
            result.Add(await this.ElementOpAsync(item, r.Tail, io, ct, quoted).ConfigureAwait(false));
        }

        return result;
    }

    private const string ScratchVariable = "__topwater_element";

    /// <summary>
    /// Applies a <c>${...}</c> operator to one value by expanding it through a scratch variable.
    /// </summary>
    private async Task<string> ElementOpAsync(string? value, string rest, Io io, CancellationToken ct, bool quoted = false)
    {
        if (rest.Length == 0)
        {
            return value ?? "";
        }

        if (value == null)
        {
            this.Environment.Remove(ScratchVariable);
        }
        else
        {
            this.Environment[ScratchVariable] = value;
        }

        try { return await this.ExpandParameterAsync(ScratchVariable + rest, io, ct, quoted).ConfigureAwait(false); }
        finally { this.Environment.Remove(ScratchVariable); }
    }

    /// <summary>
    /// Expands the subscript in <c>name[sub]</c>, as <c>unset 'a[${#a[@]}-1]'</c> needs; otherwise the subscript stays text.
    /// </summary>
    internal async Task<string> ExpandSubscriptAsync(string target, Io io, CancellationToken ct) =>
        ArrayRef(target) is { Keys: false, Tail: "" } r && r.Sub.IndexOfAny(['$', '`']) >= 0 ? $"{r.Name}[{await this.SubscriptAsync(r.Sub, io, ct).ConfigureAwait(false)}]" : target;

    private async Task<string> SubscriptAsync(string sub, Io io, CancellationToken ct) =>
        sub.IndexOfAny(['$', '`', '"', '\'']) < 0 ? sub : await this.ExpandSingleAsync(new Word(new Lexer(Unquote(sub)).LexQuoted(null)), io, ct).ConfigureAwait(false);

    private async Task AssignArrayAsync(Assignment a, Io io, CancellationToken ct)
    {
        var name = this.Resolve(a.Name);
        if (a.Elements == null)
        {
            var key = await this.ExpandSingleAsync(a.Index!, io, ct).ConfigureAwait(false);
            var value = await this.ExpandAssignmentAsync(a.Value, io, ct).ConfigureAwait(false);
            if (this.Xtrace)
            {
                io.Err.WriteLine($"+ {name}[{key}]{(a.Append ? "+=" : "=")}{TraceQuote(value)}");
            }

            this.SetVar($"{name}[{key}]", value, a.Append);
            return;
        }
        static long Total(ShellArray? array) => array?.Items.Sum(e => (long)e.Key.Length + e.Value.Length) ?? 0;
        long added = 0;
        ShellArray target;
        if (a.Append)
        {
            var before = this.Arrays.GetValueOrDefault(name);
            target = this.Writable(name);
            this.StageCopied(name, before, target);
        }
        else
        {
            this.CheckWritable(name);
            target = new ShellArray(this.Arrays.TryGetValue(name, out var old) && old.Assoc) { Epoch = this._state.Epoch };
            this.Environment.Remove(name);
        }
        foreach (var w in Parser.ParseWords(a.Elements))
        {
            // [key]=value sets that element; anything else is appended, after the usual splitting and globbing.
            if (w.Parts is [LiteralPart { Quoted: false, Text: ['[', ..] }, ..] && Parser.SplitSubscript(w, 1) is var (index, element, _))
            {
                var key = this.ArrayKey(target, await this.ExpandSingleAsync(index, io, ct).ConfigureAwait(false));
                var value = await this.ExpandSingleAsync(element, io, ct).ConfigureAwait(false);
                target.Set(key, value);
                added += key.Length + value.Length;
            }
            else
            {
                foreach (var field in await this.ExpandWordsAsync([w], io, ct).ConfigureAwait(false))
                {
                    var key = target.Next.ToString(CultureInfo.InvariantCulture);
                    target.Set(key, field);
                    added += key.Length + field.Length;
                }
            }
        }
        if (!a.Append)
        {
            this.StageDrops(name);
        }

        this.ChargeVariable(name, added, a.Append ? 0 : Total(this.Arrays.GetValueOrDefault(name)), adds: true);

        this.Arrays[name] = target;
    }

    /// <summary>
    /// Handles the array arguments of <c>local a=(x y)</c>, <c>declare -A m</c> and <c>declare -a list=()</c> here, because a
    /// built-in only receives expanded text. Returns the words left for the built-in, or <see langword="null"/> if none were
    /// array declarations.
    /// </summary>
    private async Task<List<Word>?> DeclareArraysAsync(List<Word> words, Io io, CancellationToken ct)
    {
        var flags = string.Concat(words.Skip(1).Select(w => w.UnquotedLiteral).Where(t => t is ['-', ..]));
        if (flags.Contains('p') || flags.Contains('f') || flags.Contains('F'))
        {
            return null;
        }

        bool local = words[0].Is("local") || this.InFunction && !flags.Contains('g');
        bool assoc = flags.Contains('A'), any = false;
        var attrs = string.Concat(flags.Where(c => c is 'r' or 'x')) + (words[0].Is("readonly") ? "r" : "");
        var keep = new List<Word> { words[0] };
        foreach (var w in words.Skip(1))
        {
            if (w.UnquotedLiteral is ['-', ..])
            {
                continue;
            }

            var assignment = Parser.TryAssignment(w);
            var target = assignment?.Name ?? w.UnquotedLiteral;
            if (!(assignment is { Elements: not null } || assignment == null && (assoc || flags.Contains('a')) && target is { } && Parser.IsName(target)))
            {
                keep.Add(w);
                continue;
            }

            async Task DeclareAsync()
            {
                this.DeclareArray(target!, assoc, local);
                if (assignment is { Elements: not null })
                {
                    await this.AssignArrayAsync(assignment, io, ct).ConfigureAwait(false);
                }

                if (attrs.Length > 0)
                {
                    this.SetAttrs(target!, attrs);
                }
            }

            if (flags.Contains('g') && this.InFunction)
            {
                await this.AtGlobalScopeAsync(target!, DeclareAsync).ConfigureAwait(false);
            }
            else
            {
                await DeclareAsync().ConfigureAwait(false);
            }

            any = true;
        }
        return any ? keep : null;
    }

    /// <summary>
    /// Splits <c>name[sub]rest</c> (or <c>!name[sub]</c>, for the keys), or returns <see langword="null"/> when the text does
    /// not have that shape.
    /// </summary>
    internal static (bool Keys, string Name, string Sub, string Tail)? ArrayRef(string expr)
    {
        int start = expr.StartsWith('!') ? 1 : 0, open = expr.IndexOf('[');
        if (open <= start || !Parser.IsName(expr[start..open]))
        {
            return null;
        }

        int depth = 0, k = open;
        for (; k < expr.Length; k++)
        {
            if (expr[k] == '[')
            {
                depth++;
            }
            else if (expr[k] == ']' && --depth == 0)
            {
                break;
            }
        }

        return k < expr.Length ? (start == 1, expr[start..open], expr[(open + 1)..k], expr[(k + 1)..]) : null;
    }

    private static string Unquote(string s) => s.Length >= 2 && s[0] is '"' or '\'' && s[^1] == s[0] ? s[1..^1] : s;
}
