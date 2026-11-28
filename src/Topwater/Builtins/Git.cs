// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using static Topwater.GitCore;
using FileMap = System.Collections.Generic.Dictionary<string, (string Mode, string Sha)>;

namespace Topwater;

/// <summary>
/// Implements git: a local version control system over the virtual filesystem (GitCore.cs has the formats).
/// </summary>
/// <remarks>
/// There is no network access and there are no remotes, but the .git directory it writes is a real repository. This is a
/// port of python/src/topwater/commands/git.py.
/// </remarks>
internal static partial class Git
{
    private static CommandSpec.Entry Spec => CommandSpec.Of("git");
    private static CommandSpec.SubEntry SubSpec(string sub) => Spec.Subcommands![sub];

    private static string SubMsg(string sub, string key, params (string, string)[] values) => CommandSpec.SubMessage("git", sub, key, values);
    private static GitException SubFatal(string sub, string key, params (string, string)[] values) => new(SubMsg(sub, key, values), 128);

    private static bool Full(string pattern, string text) => Regex.IsMatch(text, @"\A(?:" + pattern + @")\z");

    private sealed class Commit(string sha, string tree, List<string> parents, string author, string committer, string message)
    {
        public readonly string Sha = sha, Tree = tree, Author = author, Committer = committer, Message = message;
        public readonly List<string> Parents = parents;

        public string Subject
        {
            get
            {
                var m = this.Message.TrimStart('\n');
                int k = m.IndexOf("\n\n", StringComparison.Ordinal);
                return string.Join(" ", (k >= 0 ? m[..k] : m).Split('\n')).Trim();
            }
        }

        public string Body
        {
            get
            {
                var m = this.Message.TrimStart('\n');
                int k = m.IndexOf("\n\n", StringComparison.Ordinal);
                return k >= 0 ? m[(k + 2)..].TrimStart('\n') : "";
            }
        }
    }

    private sealed class Change(string st, string? old, string? @new)
    {
        public string St = st;
        public string? Old = old, New = @new;
        public string Path => (this.New ?? this.Old)!;
    }

    private sealed record Stat(string St, string? Old, string? New, (int Ins, int Dels)? N, long SA, long SB);

    // ---------- option parsing ----------

    private sealed class Opts
    {
        public readonly Dictionary<string, int> Flags = new(StringComparer.Ordinal);
        public readonly Dictionary<string, List<string>> Values = new(StringComparer.Ordinal);
        public readonly List<string> Args = [];  // The operands before "--".
        public List<string> Paths = [];  // The operands after "--".
        public bool DashDash;

        public bool Has(string k) => this.Flags.ContainsKey(k);
        public string? Val(string k, string? fallback = null) => this.Values.TryGetValue(k, out var v) && v.Count > 0 ? v[^1] : fallback;
        public List<string> Vals(string k) => this.Values.TryGetValue(k, out var v) ? v : [];
        public List<string> Operands => [.. this.Args, .. this.Paths];
    }

    private static GitException UsageError(string sub, string text) => new(text + "\n" + SubSpec(sub).Help.TrimEnd('\n'), 129);

    private static Opts Parse(string sub, IEnumerable<string> argList)
    {
        var (flags, valued, longs) = SubSpec(sub).Options;
        var mapping = longs.Split(',').Where(x => x != "").Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => x[1], StringComparer.Ordinal);
        var args = argList.ToList();
        if (sub is "diff" or "log" or "show")  // --color[=when] is listed as custom: it's accepted and ignored, since the output is never colored.
        {
            args = args.Where(a => !Regex.IsMatch(a, @"^--color(=.*)?\z")).ToList();
        }

        var o = new Opts();
        int i = 0;
        while (i < args.Count)
        {
            var a = args[i++];
            if (a == "--")
            {
                o.DashDash = true;
                o.Paths = args[i..];
                break;
            }
            if (a.StartsWith("--"))
            {
                var body = a[2..];
                int eqAt = body.IndexOf('=');
                bool eq = eqAt >= 0;
                string name = eq ? body[..eqAt] : body, inline = eq ? body[(eqAt + 1)..] : "";
                bool neg = name.StartsWith("no-") && !mapping.ContainsKey(name) && mapping.ContainsKey(name[3..]);
                if (!mapping.TryGetValue(neg ? name[3..] : name, out var key))
                {
                    throw UsageError(sub, Msg("unknownOption", ("option", name)));
                }

                if (neg)
                {
                    o.Flags.Remove(key);
                    o.Values.Remove(key);
                    o.Flags["!" + key] = 1;
                    continue;
                }
                if (valued.Contains(key))
                {
                    if (!eq)
                    {
                        if (i >= args.Count)
                        {
                            throw new GitException(Msg("optionNeedsValue", ("option", name)), 129);
                        }

                        inline = args[i++];
                    }
                    Add(o, key, inline);
                }
                else
                {
                    if (eq)
                    {
                        throw new GitException(Msg("optionTakesNoValue", ("option", name)), 129);
                    }

                    o.Flags[key] = o.Flags.GetValueOrDefault(key) + 1;
                }
                continue;
            }
            if (a.Length < 2 || a[0] != '-')
            {
                o.Args.Add(a);
                continue;
            }
            for (int k = 1; k < a.Length; k++)
            {
                var c = a[k].ToString();
                if (valued.Contains(c))
                {
                    var v = a[(k + 1)..];
                    if (v.Length == 0)
                    {
                        if (i >= args.Count)
                        {
                            throw new GitException(Msg("switchNeedsValue", ("option", c)), 129);
                        }

                        v = args[i++];
                    }
                    Add(o, c, v);
                    break;
                }
                if (!flags.Contains(c))
                {
                    throw UsageError(sub, Msg("unknownSwitch", ("option", c)));
                }

                o.Flags[c] = o.Flags.GetValueOrDefault(c) + 1;
            }
        }
        return o;
    }

    private static void Add(Opts o, string key, string value)
    {
        if (!o.Values.TryGetValue(key, out var list))
        {
            o.Values[key] = list = [];
        }

        list.Add(value);
        o.Flags[key] = o.Flags.GetValueOrDefault(key) + 1;
    }

    // ---------- the repository ----------

    private sealed class Repo
    {
        public readonly Cmd G;
        public readonly CommandContext Ctx;
        public readonly VirtualFileSystem Fs;
        public readonly string Top, GitDir;
        public readonly long Limit;
        private readonly GitObjectCache _cache = new();  // Objects, commits and pack delta bases, all under one byte budget.
        private Config? _config;
        private List<GitPack>? _packs;
        private readonly Dictionary<string, IgnoreRules?> _ignores = [];
        private List<IgnoreRules>? _exclude;
        public string Prefix = "";  // The working directory below the top ("sub/dir/"), for relative paths.
        public bool NoIgnore;  // Set by clean -x: nothing counts as ignored.

        public Repo(Cmd g, string top, string gitdir)
        {
            this.G = g; this.Ctx = g.Ctx; this.Fs = g.Ctx.Fs;
            this.Top = top; this.GitDir = gitdir;
            this.Limit = g.Ctx.Shell.Options.MaxStringBytes;
        }

        public void Check() => this.Ctx.CancellationToken.ThrowIfCancellationRequested();

        // Files under .git, never reached through a symbolic link.
        public string GPath(string rel)
        {
            var p = this.GitDir;
            foreach (var part in rel.Split('/'))
            {
                if (part is "" or "." or "..")
                {
                    throw Fatal("invalidPath", ("path", rel));
                }

                p += "/" + part;
                if (this.Fs.IsSymlink(p))
                {
                    throw Fatal("symlinkInGitDir", ("path", p));
                }
            }
            return p;
        }

        public byte[]? GRead(string rel)
        {
            var p = this.GPath(rel);
            if (!this.Fs.IsFile(p, false))
            {
                return null;
            }

            if (this.Fs.Stat(p).Size > this.Limit)
            {
                throw Fatal("tooLarge", ("what", p));
            }

            return this.Fs.ReadAllBytes(p);
        }

        public string? GText(string rel) => this.GRead(rel) is { } b ? Encoding.UTF8.GetString(b) : null;

        public void GWrite(string rel, byte[] data)
        {
            var p = this.GPath(rel);
            var d = p[..p.LastIndexOf('/')];
            if (!this.Fs.IsDirectory(d, false))
            {
                this.Fs.CreateDirectory(d, true);
            }

            this.Fs.WriteAllBytes(p, data);
        }

        public void GWrite(string rel, string text) => this.GWrite(rel, ByteText.Encode(text));

        public void GRemove(string rel)
        {
            var p = this.GPath(rel);
            if (this.Fs.Exists(p, false))
            {
                this.Fs.Delete(p);
            }
        }

        public bool GExists(string rel) => this.Fs.Exists(this.GPath(rel), false);

        // Objects.
        public (string Kind, byte[] Data) Obj(string sha)
        {
            if (this._cache.Get(sha) is ValueTuple<string, byte[]> hit)
            {
                return hit;
            }

            if (this.Packs().Any(p => p.Offsets.ContainsKey(sha)))
            {
                return this.Packed(sha);
            }

            var raw = Sha.IsMatch(sha) ? this.GRead($"objects/{sha[..2]}/{sha[2..]}") : null;
            if (raw == null)
            {
                return this.Packed(sha);
            }

            byte[] data;
            try
            {
                using var z = new ZLibStream(new MemoryStream(raw), CompressionMode.Decompress);
                var ms = new MemoryStream();
                var buf = new byte[81920];
                long max = this.Limit + 64;
                int n;
                while ((n = z.Read(buf, 0, buf.Length)) > 0)
                {
                    ms.Write(buf, 0, n);
                    if (ms.Length > max)
                    {
                        throw Fatal("tooLarge", ("what", $"object {sha}"));
                    }
                }
                data = ms.ToArray();
            }
            catch (InvalidDataException) { throw Fatal("corruptObject", ("object", sha)); }
            int nul = Array.IndexOf(data, (byte)0);
            var head = nul > 0 ? Encoding.ASCII.GetString(data, 0, nul).Split(' ') : [];
            if (head.Length != 2 || head[0] is not ("blob" or "tree" or "commit" or "tag") || !Regex.IsMatch(head[1], @"^[0-9]+\z")
                || !long.TryParse(head[1], out var size) || size != data.Length - nul - 1)
            {
                throw Fatal("corruptObject", ("object", sha));
            }

            var result = (head[0], data[(nul + 1)..]);
            if (ObjectId(result.Item1, result.Item2) != sha)
            {
                throw Fatal("corruptObject", ("object", sha));
            }

            this._cache.Put(sha, result, result.Item2.Length);
            return result;
        }

        /// <summary>
        /// Gets the packs under objects/pack that have an index, loaded and verified on first use.
        /// </summary>
        public List<GitPack> Packs()
        {
            if (this._packs != null)
            {
                return this._packs;
            }

            var packs = new List<GitPack>();
            const string D = "objects/pack";
            var names = this.Fs.IsDirectory(this.GPath(D), false)
                ? this.Fs.List(this.GPath(D)).Where(n => n.EndsWith(".idx", StringComparison.Ordinal)).OrderBy(n => n, ByBytes).ToList() : [];
            if (names.Count > GitPack.MaxPacks)
            {
                throw Fatal("tooLarge", ("what", this.GPath(D)));
            }

            foreach (var name in names)
            {
                var pack = this.GRead($"{D}/{name[..^4]}.pack");
                if (pack != null)  // As in git, an index without its pack is skipped.
                {
                    packs.Add(new GitPack(this.GPath($"{D}/{name[..^4]}.pack"), this.GRead($"{D}/{name}") ?? [], pack, this.Limit, this.Check, this._cache));
                    if (packs.Sum(x => (long)x.Count) > GitPack.MaxNames)
                    {
                        throw Fatal("tooLarge", ("what", this.GPath(D)));
                    }
                }
            }
            return this._packs = packs;
        }

        private (string, byte[]) Packed(string sha)
        {
            foreach (var pack in this.Packs())
            {
                if (!pack.Offsets.ContainsKey(sha))
                {
                    continue;
                }

                (string, byte[]) result;
                try { result = pack.Read(sha); }
                catch (GitPackCorrupt) { throw Fatal("corruptObject", ("object", sha)); }
                if (ObjectId(result.Item1, result.Item2) != sha)
                {
                    throw Fatal("corruptObject", ("object", sha));
                }

                this._cache.Put(sha, result, result.Item2.Length);
                return result;
            }
            throw Fatal("missingObject", ("object", sha));
        }

        public bool Has(string sha) => this.Packs().Any(p => p.Offsets.ContainsKey(sha)) || this.GExists($"objects/{sha[..2]}/{sha[2..]}");

        public string Put(string kind, byte[] data)
        {
            var sha = ObjectId(kind, data);
            var rel = $"objects/{sha[..2]}/{sha[2..]}";
            if (!this.Has(sha))
            {
                var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
                {
                    z.Write(Header(kind, data));
                }

                this.GWrite(rel, ms.ToArray());
            }
            return sha;
        }

        public string Put(string kind, string text) => this.Put(kind, ByteText.Encode(text));

        public byte[] Typed(string sha, string kind)
        {
            var (k, data) = this.Obj(sha);
            if (k != kind)
            {
                throw Fatal("wrongType", ("object", sha), ("kind", kind));
            }

            return data;
        }

        public Commit Commit(string sha)
        {
            if (this._cache.Get("commit:" + sha) is Commit c)
            {
                return c;
            }

            var data = ByteText.Decode(this.Typed(sha, "commit"));
            int k = data.IndexOf("\n\n", StringComparison.Ordinal);
            string head = k >= 0 ? data[..k] : data, message = k >= 0 ? data[(k + 2)..] : "";
            string? tree = null;
            string author = "", committer = "";
            var parents = new List<string>();
            foreach (var line in head.Split('\n'))
            {
                int sp = line.IndexOf(' ');
                string key = sp >= 0 ? line[..sp] : line, v = sp >= 0 ? line[(sp + 1)..] : "";
                switch (key)
                {
                    case "tree": tree = v; break;
                    case "parent": parents.Add(v); break;
                    case "author": author = v; break;
                    case "committer": committer = v; break;
                }
            }
            if (string.IsNullOrEmpty(tree) || !Sha.IsMatch(tree) || parents.Any(p => !Sha.IsMatch(p)))
            {
                throw Fatal("corruptObject", ("object", sha));
            }

            c = new Commit(sha, tree, parents, author, committer, message);
            this._cache.Put("commit:" + sha, c, data.Length + 200);
            return c;
        }

        public List<(string Mode, string Name, string Sha)> Tree(string sha) => ParseTree(this.Typed(sha, "tree"), sha);

        /// <summary>
        /// Maps the path of every file and link in a tree to its mode and object ID.
        /// </summary>
        public FileMap Flatten(string? treeSha, string prefix = "", int depth = 0, FileMap? output = null)
        {
            output ??= new FileMap(StringComparer.Ordinal);
            if (treeSha == null || treeSha == EmptyTree)
            {
                return output;
            }

            if (depth > MaxDepth)
            {
                throw Fatal("tooDeep", ("object", treeSha));
            }

            foreach (var (mode, name, sha) in this.Tree(treeSha))
            {
                this.Check();
                if (mode == "040000")
                {
                    this.Flatten(sha, prefix + name + "/", depth + 1, output);
                }
                else if (mode != "160000")
                {
                    output[prefix + name] = (mode, sha);
                }

                if (output.Count > 1_000_000)
                {
                    throw Fatal("tooLarge", ("what", $"tree {treeSha}"));
                }
            }
            return output;
        }

        private sealed class Node { public readonly Dictionary<string, object> Children = new(StringComparer.Ordinal); }

        public string WriteTree(FileMap files)
        {
            var root = new Node();
            foreach (var (path, id) in files)
            {
                var node = root;
                var parts = path.Split('/');
                if (parts.Length > MaxDepth)
                {
                    CheckPath(path);  // This bounds Build's recursion below.
                }

                foreach (var p in parts[..^1])
                {
                    if (!node.Children.TryGetValue(p, out var next))
                    {
                        node.Children[p] = next = new Node();
                    }

                    node = next as Node ?? throw Fatal("invalidPath", ("path", path));
                }
                node.Children[parts[^1]] = id;
            }
            string Build(Node node)
            {
                var entries = new List<(string, string, string)>();
                foreach (var (name, v) in node.Children)
                {
                    entries.Add(v is Node n ? ("040000", name, Build(n)) : (((string Mode, string Sha))v).Mode is var m ? (m, name, (((string Mode, string Sha))v).Sha) : default);
                }

                return this.Put("tree", TreeBytes(entries));
            }
            return Build(root);
        }

        // Refs.

        /// <summary>
        /// Gets the object a ref (<c>HEAD</c>, <c>refs/heads/x</c> and so on) points to, following symbolic refs, or
        /// <see langword="null"/> when the ref doesn't exist.
        /// </summary>
        public string? ReadRef(string name, int depth = 0)
        {
            if (depth > 5)
            {
                return null;
            }

            if (!Regex.IsMatch(name, @"^[A-Za-z0-9_./-]+\z") || name.Contains("..") || name.Split('/').Any(p => p is "" or "."))
            {
                return null;  // refs/heads/. (from `git checkout .`) names no ref.
            }

            var text = !this.Fs.IsDirectory(this.GPath(name), false) ? this.GText(name) : null;
            if (text != null)
            {
                text = text.Trim();
                if (text.StartsWith("ref:"))
                {
                    return this.ReadRef(text[4..].Trim(), depth + 1);
                }

                return Sha.IsMatch(text) ? text : null;
            }
            return this.Packed().GetValueOrDefault(name);
        }

        public Dictionary<string, string> PackedRefs() => new(this.Packed(), StringComparer.Ordinal);

        private (byte[]? Raw, Dictionary<string, string> Refs) _packed = (null, []);

        /// <summary>
        /// Gets the parsed packed-refs file, parsing it again only when its bytes have changed.
        /// </summary>
        /// <remarks>
        /// <see cref="ReadRef"/> falls back to it for every ref, so without this a command over many branches would parse the
        /// whole file once per branch.
        /// </remarks>
        private Dictionary<string, string> Packed()
        {
            var raw = this.GRead("packed-refs") ?? [];
            if (this._packed.Raw is { } seen && seen.AsSpan().SequenceEqual(raw))
            {
                return this._packed.Refs;
            }

            var output = new Dictionary<string, string>(StringComparer.Ordinal);
            this._packed = (raw, output);
            foreach (var line in Encoding.UTF8.GetString(raw).Split('\n'))
            {
                var parts = line.Split(' ');
                if (parts.Length == 2 && Sha.IsMatch(parts[0]) && PackedNameOk(parts[1]))
                {
                    output[parts[1]] = parts[0];
                }
            }
            return output;
        }

        /// <summary>
        /// Checks that a packed-refs name is one git could have written: under refs/, made of the characters loose refs allow,
        /// with no empty, '.'-led or '..' component and no .lock name, so that nothing read from the file can name a path
        /// outside refs/.
        /// </summary>
        private static bool PackedNameOk(string name) =>
            name.StartsWith("refs/", StringComparison.Ordinal) && Regex.IsMatch(name, @"^[A-Za-z0-9_./-]+\z")
            && name.Split('/').All(c => c.Length > 0 && c[0] != '.' && !c.EndsWith(".lock", StringComparison.Ordinal));

        /// <summary>
        /// Gets the branch HEAD names (<c>refs/heads/x</c>), or <see langword="null"/> when HEAD is detached.
        /// </summary>
        public string? HeadRef()
        {
            var text = (this.GText("HEAD") ?? "").Trim();
            if (!text.StartsWith("ref:"))
            {
                return null;
            }

            var target = text[4..].Trim();
            if (!ValidHeadTarget(target))
            {
                throw Fatal("badSymbolicRef", ("path", "HEAD"), ("target", target));
            }

            return target;
        }

        public string? Head() => this.ReadRef("HEAD");

        public string? Branch()
        {
            var r = this.HeadRef();
            return r != null && r.StartsWith("refs/heads/") ? r["refs/heads/".Length..] : r;
        }

        public void UpdateRef(string name, string sha, string? log = null)
        {
            if (name == "HEAD" && this.HeadRef() is { } hr)
            {
                name = hr;
            }

            var old = this.ReadRef(name) ?? new string('0', 40);
            this.GWrite(name, sha + "\n");
            if (log != null)
            {
                this.Reflog(name, old, sha, log);
                if (this.HeadRef() == name)
                {
                    this.Reflog("HEAD", old, sha, log);
                }
            }
        }

        public void Reflog(string name, string old, string @new, string message)
        {
            var who = this.G.Ident("committer", required: false);
            var line = ByteText.Encode($"{old} {@new} {who}\t{message}\n");
            var rel = "logs/" + name;
            this.GWrite(rel, [.. this.GRead(rel) ?? [], .. line]);
        }

        /// <summary>
        /// Points HEAD at a branch (<c>refs/heads/x</c>) or, when detached, at a commit.
        /// </summary>
        public void SetHead(string target, string? log = null, bool detach = false)
        {
            var old = this.Head() ?? new string('0', 40);
            this.GWrite("HEAD", detach ? target + "\n" : $"ref: {target}\n");
            if (log != null)
            {
                this.Reflog("HEAD", old, detach ? target : this.ReadRef(target) ?? new string('0', 40), log);
            }
        }

        public void DeleteRef(string name)
        {
            this.GRemove(name);
            this.GRemove("logs/" + name);
            var packed = this.GText("packed-refs");
            if (!string.IsNullOrEmpty(packed) && packed.Contains(" " + name))
            {
                var output = new List<string>();
                bool skip = false;
                foreach (var line in packed.Split('\n'))
                {
                    if (skip && line.StartsWith('^'))
                    {
                        continue;
                    }

                    skip = line.EndsWith(" " + name);
                    if (!skip)
                    {
                        output.Add(line);
                    }
                }
                this.GWrite("packed-refs", string.Join("\n", output));
            }
        }

        /// <summary>
        /// Lists the refs under a prefix (such as <c>refs/heads/</c>), loose and packed, as name and object ID pairs sorted by
        /// name.
        /// </summary>
        public List<(string Name, string Sha)> Refs(string prefix)
        {
            var found = this.PackedRefs().Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(StringComparer.Ordinal);
            var top = prefix.TrimEnd('/');
            if (this.Fs.IsDirectory(this.GPath(top), false))
            {
                var stack = new List<string> { top };
                while (stack.Count > 0)
                {
                    var rel = stack[^1];
                    stack.RemoveAt(stack.Count - 1);
                    foreach (var name in this.Fs.List(this.GPath(rel)))
                    {
                        this.Check();
                        var p = rel + "/" + name;
                        var full = this.GPath(p);
                        if (this.Fs.IsDirectory(full, false))
                        {
                            stack.Add(p);
                        }
                        else if (this.Fs.IsFile(full, false))
                        {
                            var v = (this.GText(p) ?? "").Trim();
                            if (Sha.IsMatch(v))
                            {
                                found[p] = v;
                            }
                        }
                        if (found.Count > 100_000)
                        {
                            throw Fatal("tooLarge", ("what", "refs"));
                        }
                    }
                }
            }
            return found.Select(kv => (kv.Key, kv.Value)).OrderBy(kv => kv.Key, ByBytes).ToList();
        }

        // The index.
        public List<Entry> Index() => this.GRead("index") is { } data ? ReadIndex(data, 1_000_000) : [];

        public void SaveIndex(IEnumerable<Entry> entries) => this.GWrite("index", WriteIndex(entries));

        public Dictionary<string, Dictionary<int, Entry>> Unmerged(List<Entry>? entries = null)
        {
            var output = new Dictionary<string, Dictionary<int, Entry>>(StringComparer.Ordinal);
            foreach (var e in entries ?? this.Index())
            {
                if (e.Stage != 0)
                {
                    if (!output.TryGetValue(e.Path, out var st))
                    {
                        output[e.Path] = st = [];
                    }

                    st[e.Stage] = e;
                }
            }

            return output;
        }

        public Dictionary<string, Entry> Stage0(List<Entry>? entries = null)
        {
            var output = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var e in entries ?? this.Index())
            {
                if (e.Stage == 0)
                {
                    output[e.Path] = e;
                }
            }

            return output;
        }

        // The config file.
        public Config Config() => this._config ??= new Config(this.GText("config") ?? "");

        public void SaveConfig() => this.GWrite("config", Encoding.UTF8.GetBytes(this.Config().Text()));

        // The work tree.
        public string Wt(string rel) => rel.Length > 0 ? this.Top.TrimEnd('/') + "/" + rel : this.Top;

        /// <summary>
        /// Checks whether the parent directories of <paramref name="rel"/> are real directories (git never looks through a
        /// symbolic link).
        /// </summary>
        public bool WtReachable(string rel)
        {
            var p = this.Top.TrimEnd('/');
            var parts = rel.Split('/');
            for (int k = 0; k < parts.Length - 1; k++)
            {
                p += "/" + parts[k];
                if (k % 32 == 31)
                {
                    this.Check();
                }

                if (!this.Fs.IsDirectory(p, false))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>
        /// Gets the mode and data of a work tree file or link, or <see langword="null"/> when there is none.
        /// </summary>
        public (string Mode, byte[] Data)? WtStat(string rel)
        {
            if (!this.WtReachable(rel))
            {
                return null;
            }

            var p = this.Wt(rel);
            if (this.Fs.IsSymlink(p))
            {
                return ("120000", ByteText.Encode(this.Fs.ReadLink(p)));
            }

            if (!this.Fs.IsFile(p, false))
            {
                return null;
            }

            var st = this.Fs.Stat(p);
            if (st.Size > this.Limit)
            {
                throw Fatal("tooLarge", ("what", rel));
            }

            return ((st.Mode & 0x40) != 0 ? "100755" : "100644", this.Fs.ReadAllBytes(p));
        }

        /// <summary>
        /// Gets the mode and blob ID of a work tree path, or <see langword="null"/> when there is none.
        /// </summary>
        public (string Mode, string Sha)? WtId(string rel) => this.WtStat(rel) is { } s ? (s.Mode, ObjectId("blob", s.Data)) : null;

        public void WtWrite(string rel, (string Mode, string Sha) t) => this.WtWrite(rel, t.Mode, t.Sha);

        public void WtWrite(string rel, string mode, string sha)
        {
            CheckPath(rel);
            var data = this.Typed(sha, "blob");
            var p = this.Top;
            var parts = rel.Split('/');
            foreach (var part in parts[..^1])
            {
                p += "/" + part;
                if (this.Fs.IsSymlink(p) || (this.Fs.Exists(p, false) && !this.Fs.IsDirectory(p, false)))
                {
                    this.Fs.Delete(p);
                }

                if (!this.Fs.Exists(p, false))
                {
                    this.Fs.CreateDirectory(p);
                }
            }
            var full = this.Wt(rel);
            if (this.Fs.IsSymlink(full) || this.Fs.IsDirectory(full, false))
            {
                this.Fs.Delete(full, recursive: true);
            }

            if (mode == "120000")
            {
                if (this.Fs.Exists(full, false))
                {
                    this.Fs.Delete(full);
                }

                this.Fs.CreateSymlink(full, ByteText.Decode(data));
                return;
            }
            this.Fs.WriteAllBytes(full, data);
            int want = (mode == "100755" ? 0x1FF : 0x1B6) & ~this.Fs.Umask;
            if ((this.Fs.Stat(full).Mode & 0x1FF) != want)
            {
                this.Fs.Chmod(full, want);
            }
        }

        public void WtRemove(string rel)
        {
            if (!this.WtReachable(rel))
            {
                return;
            }

            var full = this.Wt(rel);
            if (this.Fs.Exists(full, false) && !this.Fs.IsDirectory(full, false))
            {
                this.Fs.Delete(full);
            }
            // Empty parent directories are removed too.
            var parts = rel.Split('/').ToList();
            parts.RemoveAt(parts.Count - 1);
            while (parts.Count > 0)
            {
                var d = this.Wt(string.Join("/", parts));
                if (this.G.Cwd == d || this.G.Cwd.StartsWith(d + "/", StringComparison.Ordinal))
                {
                    break;  // The directory git runs in stays.
                }

                if (this.Fs.IsDirectory(d, false) && this.Fs.List(d).Count == 0)
                {
                    this.Fs.Delete(d);
                }
                else
                {
                    break;
                }

                parts.RemoveAt(parts.Count - 1);
            }
        }

        public Entry EntryFor(string rel, (string Mode, string Sha) t) => this.EntryFor(rel, t.Mode, t.Sha);

        public Entry EntryFor(string rel, string mode, string sha)
        {
            try
            {
                var st = this.Fs.Stat(this.Wt(rel), false);
                return new Entry(rel, sha, mode, 0, Epoch(st.Modified), st.Size);
            }
            catch (ShellException) { return new Entry(rel, sha, mode); }
        }

        private IReadOnlyList<string>? ListOrNull(string path)
        {
            try { return this.Fs.List(path); }
            catch (ShellException) { return null; }
        }

        /// <summary>
        /// Lists every file and link under <paramref name="base"/> (relative to the top), without descending into .git,
        /// symbolic links or nested repositories, which come back as 'dir/' entries.
        /// </summary>
        public IEnumerable<string> Walk(string @base = "")
        {
            var stack = new List<string> { @base };
            int count = 0;
            while (stack.Count > 0)
            {
                var rel = stack[^1];
                stack.RemoveAt(stack.Count - 1);
                var names = this.ListOrNull(this.Wt(rel));
                if (names == null)
                {
                    continue;
                }

                foreach (var name in names.Order(GitCore.Ordinal).ToList())
                {
                    if (++count % 256 == 0)
                    {
                        this.Check();
                    }

                    if (name == ".git")
                    {
                        continue;
                    }

                    var r = rel.Length > 0 ? rel + "/" + name : name;
                    var p = this.Wt(r);
                    if (this.Fs.IsDirectory(p, false))
                    {
                        if (this.Fs.Exists(p + "/.git", false))
                        {
                            yield return r + "/";
                        }
                        else
                        {
                            stack.Add(r);
                        }
                    }
                    else
                    {
                        yield return r;
                    }
                }
            }
        }

        public IReadOnlyList<string>? List(string path) => this.ListOrNull(path);

        private IgnoreRules? IgnoreRulesFor(string d)
        {
            if (!this._ignores.TryGetValue(d, out var rules))
            {
                var rel = (d.Length > 0 ? d + "/" : "") + ".gitignore";
                var p = this.Wt(rel);
                if (this.WtReachable(rel) && this.Fs.IsFile(p, false) && this.Fs.Stat(p).Size <= 1 << 20)
                {
                    rules = new IgnoreRules(Encoding.UTF8.GetString(this.Fs.ReadAllBytes(p)), d);
                }

                this._ignores[d] = rules;
            }
            return rules;
        }

        private List<IgnoreRules> ExcludeRules()
        {
            if (this._exclude == null)
            {
                this._exclude = [];
                var t = this.GText("info/exclude");
                if (!string.IsNullOrEmpty(t))
                {
                    this._exclude.Add(new IgnoreRules(t, ""));
                }
            }
            return this._exclude;
        }

        /// <summary>
        /// Checks whether an untracked path is ignored, by the .gitignore files from its own directory up and then by
        /// info/exclude.
        /// </summary>
        /// <remarks>
        /// A path inside an ignored directory is ignored too.
        /// </remarks>
        public bool Ignored(string rel, bool isDir = false)
        {
            if (this.NoIgnore)
            {
                return false;
            }

            var parts = rel.Split('/');
            for (int i = 1; i < parts.Length; i++)
            {
                if (this.IgnoredHere(string.Join("/", parts[..i]), true))
                {
                    return true;
                }
            }

            return this.IgnoredHere(rel, isDir);
        }

        private bool IgnoredHere(string rel, bool isDir)
        {
            var parts = rel.Split('/');
            for (int i = parts.Length - 1; i >= 0; i--)
            {
                if (this.IgnoreRulesFor(string.Join("/", parts[..i])) is { } r && r.Match(rel, isDir) is { } m)
                {
                    return m;
                }
            }

            foreach (var r in this.ExcludeRules())
            {
                if (r.Match(rel, isDir) is { } m)
                {
                    return m;
                }
            }

            return false;
        }

        // Paths as the user gives and sees them.

        /// <summary>
        /// Turns a path the user typed (relative to the working directory) into one relative to the top, failing when it is
        /// outside the repository.
        /// </summary>
        public string FromUser(string path)
        {
            var full = VirtualFileSystem.Normalize(this.G.Cwd, path);
            if (full == this.Top)
            {
                return "";
            }

            var top = this.Top.TrimEnd('/');
            if (!full.StartsWith(top + "/", StringComparison.Ordinal))
            {
                throw Fatal("outsideRepo", ("path", path), ("top", this.Top));
            }

            return full[(top.Length + 1)..];
        }

        /// <summary>
        /// Shows <paramref name="rel"/> (relative to the top) as seen from the working directory.
        /// </summary>
        public string Show(string rel)
        {
            if (this.Prefix.Length == 0)
            {
                return rel;
            }

            var pre = this.Prefix.TrimEnd('/').Split('/');
            bool trailing = rel.EndsWith('/');
            var parts = rel.TrimEnd('/').Split('/');
            int k = 0;
            while (k < pre.Length && k < parts.Length && pre[k] == parts[k])
            {
                k++;
            }

            var output = string.Join("/", Enumerable.Repeat("..", pre.Length - k).Concat(parts[k..]));
            var shown = trailing && output.Length > 0 ? output + "/" : output;
            return shown.Length > 0 ? shown : "./";
        }
    }
}
