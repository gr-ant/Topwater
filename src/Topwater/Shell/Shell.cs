// Copyright (c) Grant Miller. Licensed under the MIT License.

// The Shell class: its state, constructor, clock, command registration, RunAsync and limits. See docs/architecture.md.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Topwater.Parsing;

namespace Topwater;

/// <summary>
/// A simulated bash session. Give the model a single "bash" tool and pass each of its commands to <see cref="RunAsync(string, CancellationToken)"/>.
/// </summary>
/// <remarks>
/// The shell's state (working directory, environment, aliases, functions and files) persists from one call to the next.
/// </remarks>
public sealed partial class Shell
{
    // ---------- state and constructor ----------

    private readonly Dictionary<string, RegisteredCommand> _commands = new(StringComparer.Ordinal);
    private readonly List<string> _history = [];
    private Stack<Dictionary<string, (string? Value, string? Attrs)>> _locals = new();
    private Stack<Dictionary<string, ShellArray?>> _localArrays = new();
    internal Dictionary<string, ShellArray> Arrays = new(StringComparer.Ordinal);
    // Epochs are unique across all shells, so an array that a snapshot or fork shares is never written in place (see Writable).
    private static int s_epochs;
    private static int NextEpoch() => Interlocked.Increment(ref s_epochs);
    private int _epoch = NextEpoch();
    private string _cwd = "/";
    private int _condDepth;
    private Flow? _running; // The flow that holds the baton while a pipeline runs (see Flow).
    private CallBudget? _budget;
    /// <summary>
    /// Gets the budget of the running call, or of the last one: what it holds, its steps (docs/limits.md).
    /// </summary>
    internal CallBudget Budget => this._budget ??= new CallBudget(this);
    private long _heldArgs; // The arguments of the programs this flow is running, which a waiting stage holds.

    /// <summary>
    /// Initializes a new instance of the <see cref="Shell"/> class: a fresh machine with a standard Linux file system, the
    /// built-in commands, and the user, host name and limits given in <paramref name="options"/>.
    /// </summary>
    /// <param name="options">The options for the new shell, or <see langword="null"/> for the defaults.</param>
    public Shell(ShellOptions? options = null) : this(options ?? new ShellOptions(), null) { }

    /// <param name="options">The options for the new shell.</param>
    /// <param name="forked">
    /// The fork's file system. When it is set, the machine is not seeded and no built-ins are registered (see <see cref="Fork"/>).
    /// </param>
    private Shell(ShellOptions options, VirtualFileSystem? forked)
    {
        this.Options = options;
        this.Effects = new EffectGate(this);
        this.Fs = forked ?? this.Options.FileSystem ?? new VirtualFileSystem();
        if (this.Options.Labels is { Mode: not LabelMode.Off } labels)
        {
            if (labels is { Mode: LabelMode.Enforce, OnViolation: LabelViolationAction.Ask } && this.Options.EffectApprover is null)
            {
                throw new ArgumentException("Labels.OnViolation = Ask needs ShellOptions.EffectApprover", nameof(options));
            }

            this.Labels = new LabelFlow(this, labels);
        }

        if (this.Options.Audit is { } audit)
        {
            this.AuditTrail = new AuditTrail(audit);
        }

        if (this.Options.OutputOverflow is { } overflow && (overflow.Keep < 1 || overflow.MaxBytes < 1))
        {
            throw new ArgumentException("OutputOverflow.Keep and OutputOverflow.MaxBytes must be at least 1", nameof(options));
        }

        if (this.Fs.Owner is Shell other && other != this && (other.Labels != null || this.Labels != null))
        {
            // The labels live in the tree, and the other shell's agent would read and write it without them.
            throw new ArgumentException("ShellOptions.FileSystem already belongs to another shell; a shell that tracks labels can't share one", nameof(options));
        }

        this.Fs.Owner ??= this;
        if (this.Fs.Owner == this)
        {
            this.Fs.Flow = this.Labels;
        }

        this._mounts = new MountManager(this);
        this.Fs.MountOf ??= p => this._mounts.Find(p)?.Path;
        this.Fs.Capacity = this.Options.MaxFileSystemBytes;
        this._virtualNow = this.Options.StartTime?.UtcDateTime;
        if (this.Options.RandomSeed is { } seed)
        {
            this._random = (ulong)seed;
        }

        this.Fs.Clock = () => this.Now;
        this._secondsBase = this.Now;
        if (forked != null)
        {
            return;
        }

        var user = this.Options.User;
        var home = "/home/" + user;
        foreach (var dir in new[] { home, "/tmp", "/var/tmp", "/usr/bin", "/bin", "/usr/local/bin", "/opt", "/etc", "/dev/fd", "/var/log" })
        {
            this.Fs.CreateDirectory(dir, parents: true);
        }

        if (!this.Fs.Exists("/etc/os-release"))
        {
            this.Fs.CreateDirectory("/usr/lib", parents: true);
            this.Fs.WriteAllText("/usr/lib/os-release", OsRelease);
            this.Fs.CreateSymlink("/etc/os-release", "../usr/lib/os-release");
        }
        this.Fs.WriteAllText("/etc/hostname", this.Options.Hostname + "\n");
        if (!this.Fs.Exists("/etc/issue"))
        {
            this.Fs.WriteAllText("/etc/issue", "Ubuntu 24.04.1 LTS \\n \\l\n\n");
        }

        if (!this.Fs.Exists("/etc/issue.net"))
        {
            this.Fs.WriteAllText("/etc/issue.net", "Ubuntu 24.04.1 LTS\n");
        }

        if (!this.Fs.Exists("/etc/passwd"))
        {
            this.Fs.WriteAllText("/etc/passwd", $"root:x:0:0:root:/root:/bin/bash\n{user}:x:1000:1000:{user}:{home}:/bin/bash\n");
        }

        this.Fs.WriteAllText("/dev/null", "");
        this.SeedSystemFiles(user, home);
        // The agent has a regular (non-root) account: it owns its home directory, and the system areas belong to root.
        this.Fs.CreateDirectory("/root", parents: true);
        this.Fs.Chmod("/root", Oct("700"));
        this.Fs.SetOwner(home, user, recursive: true);
        this.Fs.Chmod(home, Oct("750"));
        this.Fs.Chmod("/tmp", Oct("1777"));
        this.Fs.Chmod("/var/tmp", Oct("1777"));
        this.Fs.Chmod("/dev/null", Oct("666"));
        this.Environment["HOME"] = home;
        this.Environment["USER"] = user;
        this.Environment["LOGNAME"] = user;
        this.Environment["HOSTNAME"] = this.Options.Hostname;
        this.Environment["SHELL"] = "/bin/bash";
        this.Environment["PATH"] = "/usr/local/bin:/usr/bin:/bin";
        this.Environment["LANG"] = "C.UTF-8";
        this.Environment["TERM"] = "xterm-256color";
        this.Cwd = home;
        Builtins.RegisterAll(this);
        this._builtinNames = [.. this._commands.Keys];
        // The system was "installed" months ago; only the agent's home and the temporary directories are new.
        foreach (var dir in new[] { "/bin", "/usr", "/etc", "/dev", "/opt", "/root", "/var/log", "/var/lib", "/var/cache", "/var/backups", "/var/local", "/var/mail", "/var/opt", "/var/spool", "/run", "/boot", "/lib", "/lib64", "/media", "/mnt", "/sbin", "/srv" })
        {
            this.Fs.SetModified(dir, this.InstalledAt, recursive: true);
        }

        foreach (var link in new[] { "/var/run", "/var/lock" })
        {
            if (this.Fs.IsSymlink(link))
            {
                this.Fs.SetModifiedTime(link, this.InstalledAt, follow: false);
            }
        }

        foreach (var path in new[] { "/", "/home", "/var", home + "/.bashrc", home + "/.profile", home + "/.bash_logout" })
        {
            this.Fs.SetModified(path, this.InstalledAt);
        }
    }

    /// <summary>
    /// Writes the ordinary clutter of a Linux install. A model that looks around and finds four files in /etc, no dotfiles
    /// and no /proc starts wondering what kind of machine it is on, and spends its turns investigating.
    /// </summary>
    /// <param name="user">The agent's user name.</param>
    /// <param name="home">The agent's home directory.</param>
    private void SeedSystemFiles(string user, string home)
    {
        foreach (var dir in s_systemDirs)
        {
            this.Fs.CreateDirectory(dir, parents: true);
        }
        // These are unreadable to an ordinary user, so `find /` reports "Permission denied" and exits 1, as it does on Ubuntu.
        foreach (var dir in new[] { "/var/cache/ldconfig", "/var/cache/apt/archives/partial", "/proc/tty/driver" })
        {
            this.Fs.Chmod(dir, Oct("700"));
        }

        this.Fs.Chmod("/run/lock", Oct("1777"));
        Link("/var/run", "/run");
        Link("/var/lock", "/run/lock");
        Link("/usr/local/man", "share/man");

        void Seed(string path, string content) { if (!this.Fs.Exists(path)) { this.Fs.WriteAllText(path, content); } }
        void Link(string path, string target) { if (!this.Fs.Exists(path) && !this.Fs.IsSymlink(path)) { this.Fs.CreateSymlink(path, target); } }
        Seed("/etc/hosts", $"127.0.0.1\tlocalhost\n127.0.1.1\t{this.Options.Hostname}\n\n::1\tip6-localhost ip6-loopback\nfe00::0\tip6-localnet\nff02::1\tip6-allnodes\nff02::2\tip6-allrouters\n");
        Seed("/etc/group", $"root:x:0:\nadm:x:4:\nsudo:x:27:\nusers:x:100:\n{user}:x:1000:\n");
        Seed("/etc/shells", "# Shells a user may have as a login shell\n/bin/sh\n/usr/bin/sh\n/bin/bash\n/usr/bin/bash\n/bin/rbash\n/usr/bin/rbash\n/usr/bin/dash\n");
        Seed("/etc/debian_version", "trixie/sid\n");
        Seed("/var/lib/shells.state", "");
        Seed("/etc/profile", EtcProfile);
        Seed("/etc/bash.bashrc", EtcBashrc);
        Seed("/etc/profile.d/01-locale-fix.sh", "# Use the C.UTF-8 locale when none is set.\nexport LANG=\"${LANG:-C.UTF-8}\"\n");
        Seed("/etc/timezone", "Etc/UTC\n");
        Seed("/etc/resolv.conf", "nameserver 127.0.0.53\noptions edns0 trust-ad\n");
        Seed("/etc/lsb-release", "DISTRIB_ID=Ubuntu\nDISTRIB_RELEASE=24.04\nDISTRIB_CODENAME=noble\nDISTRIB_DESCRIPTION=\"Ubuntu 24.04.1 LTS\"\n");
        Seed("/etc/fstab", "# <file system> <mount point> <type> <options> <dump> <pass>\n/dev/sda1\t/\text4\tdefaults\t0 1\n");

        // These files agree with what uname, nproc, free, df and uptime print.
        Seed("/proc/version", "Linux version 6.8.0-generic (buildd@lcy02-amd64-047) (x86_64-linux-gnu-gcc-13 (Ubuntu 13.2.0-23ubuntu4) 13.2.0, GNU ld (GNU Binutils for Ubuntu) 2.42) #1 SMP PREEMPT_DYNAMIC\n");
        Seed("/proc/cpuinfo", string.Concat(Enumerable.Range(0, 4).Select(i =>
            $"processor\t: {i}\nvendor_id\t: GenuineIntel\ncpu family\t: 6\nmodel\t\t: 85\nmodel name\t: Intel(R) Xeon(R) Platinum 8259CL CPU @ 2.50GHz\ncpu MHz\t\t: 2499.998\ncache size\t: 36608 KB\nphysical id\t: 0\nsiblings\t: 4\ncore id\t\t: {i / 2}\ncpu cores\t: 2\nbogomips\t: 4999.99\n\n")));
        Seed("/proc/meminfo", "MemTotal:        8014880 kB\nMemFree:         3984512 kB\nMemAvailable:    5748660 kB\nBuffers:          182272 kB\nCached:          2018752 kB\nSwapTotal:       2097148 kB\nSwapFree:        2097148 kB\nShmem:             12288 kB\n");
        Seed("/proc/mounts", "/dev/sda1 / ext4 rw,relatime 0 0\nproc /proc proc rw,nosuid,nodev,noexec,relatime 0 0\nsysfs /sys sysfs rw,nosuid,nodev,noexec,relatime 0 0\ntmpfs /dev/shm tmpfs rw,nosuid,nodev 0 0\n");
        Seed("/proc/uptime", "274320.42 1082431.77\n");
        Seed("/proc/loadavg", "0.08 0.03 0.01 1/142 4242\n");
        // The shell's own process: /proc/self points at it ($$ is 4242).
        var uid = user == "root" ? 0 : 1000;
        Seed("/proc/4242/comm", "bash\n");
        Seed("/proc/4242/cmdline", "bash\0");
        Seed("/proc/4242/status", $"Name:\tbash\nState:\tS (sleeping)\nPid:\t4242\nPPid:\t1\nUid:\t{uid}\t{uid}\t{uid}\t{uid}\nGid:\t{uid}\t{uid}\t{uid}\t{uid}\n");
        Link("/proc/self", "4242");

        foreach (var dir in new[] { "/etc/skel", home })
        {
            Seed(dir + "/.profile", DotProfile);
            Seed(dir + "/.bash_logout", DotBashLogout);
            Seed(dir + "/.bashrc", DotBashrc);
        }
    }

    private static readonly string[] s_systemDirs =
    [
        "/boot", "/lib", "/lib64", "/media", "/mnt", "/proc/4242", "/proc/tty/driver", "/run/lock", "/sbin", "/srv", "/sys",
        "/etc/profile.d", "/etc/skel", "/usr/games", "/usr/include", "/usr/lib64", "/usr/libexec", "/usr/sbin", "/usr/src",
        "/usr/local/etc", "/usr/local/games", "/usr/local/include", "/usr/local/lib", "/usr/local/sbin", "/usr/local/share/man", "/usr/local/src",
        "/usr/share/base-files", "/usr/share/bash-completion", "/usr/share/common-licenses", "/usr/share/doc", "/usr/share/info", "/usr/share/locale",
        "/usr/share/man", "/usr/share/misc", "/usr/share/terminfo",
        "/var/backups", "/var/cache/apt/archives/partial", "/var/cache/debconf", "/var/cache/ldconfig", "/var/lib/apt", "/var/lib/dpkg", "/var/lib/misc", "/var/lib/pam", "/var/lib/systemd",
        "/var/local", "/var/mail", "/var/opt", "/var/spool",
    ];

    // Ubuntu's files, rewritten in our own words with the same effect. A login shell reads /etc/profile, which runs
    // /etc/profile.d/*.sh; an interactive shell reads ~/.bashrc; a non-interactive one (every tool call) reads neither.
    private const string OsRelease = "PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\nNAME=\"Ubuntu\"\nVERSION_ID=\"24.04\"\nVERSION=\"24.04.1 LTS (Noble Numbat)\"\nVERSION_CODENAME=noble\nID=ubuntu\nID_LIKE=debian\nHOME_URL=\"https://www.ubuntu.com/\"\nSUPPORT_URL=\"https://help.ubuntu.com/\"\nBUG_REPORT_URL=\"https://bugs.launchpad.net/ubuntu/\"\nPRIVACY_POLICY_URL=\"https://www.ubuntu.com/legal/terms-and-policies/privacy-policy\"\nUBUNTU_CODENAME=noble\nLOGO=ubuntu-logo\n";
    private const string EtcProfile = "# Read by every login shell (bash -l, sh -l).\n\n# interactive bash: the shared settings in /etc/bash.bashrc\nif [ \"${PS1-}\" ] && [ \"${BASH-}\" ] && [ -f /etc/bash.bashrc ]; then\n  . /etc/bash.bashrc\nfi\n\n# then each script in /etc/profile.d\nif [ -d /etc/profile.d ]; then\n  for i in /etc/profile.d/*.sh; do\n    [ -r \"$i\" ] && . \"$i\"\n  done\n  unset i\nfi\n";
    private const string EtcBashrc = "# Shared settings for interactive bash shells.\n\n# nothing to do for scripts and bash -c\n[ -z \"${PS1-}\" ] && return\n\nshopt -s checkwinsize\nPS1='\\u@\\h:\\w\\$ '\n";
    private const string DotProfile = "# Read by login shells, unless ~/.bash_profile or ~/.bash_login exists.\n\n# bash: also read ~/.bashrc\nif [ -n \"$BASH_VERSION\" ] && [ -f \"$HOME/.bashrc\" ]; then\n    . \"$HOME/.bashrc\"\nfi\n\n# your own programs, when you have them\nfor d in \"$HOME/bin\" \"$HOME/.local/bin\"; do\n    [ -d \"$d\" ] && PATH=\"$d:$PATH\"\ndone\nunset d\n";
    private const string DotBashLogout = "# Run when a login shell exits.\n";
    private const string DotBashrc = "# Settings for interactive bash shells.\n\n# scripts and bash -c stop here\ncase $- in\n    *i*) ;;\n      *) return;;\nesac\n\n# history: skip duplicates and lines that start with a space\nHISTCONTROL=ignoreboth\nHISTSIZE=1000\nHISTFILESIZE=2000\nshopt -s histappend checkwinsize\n\nPS1='\\u@\\h:\\w\\$ '\n\n# colour and shorthands\nalias ls='ls --color=auto'\nalias grep='grep --color=auto'\nalias ll='ls -alF'\nalias la='ls -A'\nalias l='ls -CF'\n\n[ -f ~/.bash_aliases ] && . ~/.bash_aliases\n";

    private DateTime InstalledAt => (this._virtualNow is null ? DateTime.Today : this.Options.StartTime!.Value.UtcDateTime.Date).AddDays(-142).AddHours(9).AddMinutes(13);

    // The bash builtins that have no program file on a real system. Listing them in /bin makes a model suspicious.
    private HashSet<string>? _builtinNames;

    internal static int Oct(string s) => Convert.ToInt32(s, 8);
    private int _procSubCount;

    /// <summary>
    /// Gets the options the shell was created with.
    /// </summary>
    public ShellOptions Options { get; }
    /// <summary>
    /// Gets the machine's in-memory file system.
    /// </summary>
    public VirtualFileSystem Fs { get; }
    /// <summary>
    /// Gets the shell's environment variables, by name.
    /// </summary>
    public Dictionary<string, string> Environment { get; internal set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets the aliases defined with <c>alias</c>, by name.
    /// </summary>
    public Dictionary<string, string> Aliases { get; private set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets the command lines run so far, oldest first.
    /// </summary>
    public IReadOnlyList<string> History => this._history;
    /// <summary>
    /// Gets every command the shell can run, built-in and registered, by name.
    /// </summary>
    public IReadOnlyDictionary<string, RegisteredCommand> Commands => this._commands;
    /// <summary>
    /// Gets the exit status of the last command line (<c>$?</c>).
    /// </summary>
    public int LastExitCode { get; private set; }

    internal Dictionary<string, FunctionDef> Functions { get; private set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets bash's hash table: where each command name was found on PATH, and how often it was looked up since.
    /// </summary>
    internal Dictionary<string, (string Path, int Hits)> Hashed { get; private set; } = new(StringComparer.Ordinal);
    private string? _hashedFor; // The PATH the table was filled from; any change to PATH empties the table.
    internal List<string> Positional { get; set; } = [];
    internal bool Errexit { get; set; }
    internal bool Pipefail { get; set; }
    internal bool Nounset { get; set; }
    internal bool Noglob { get; set; }
    internal bool Xtrace { get; set; }
    internal bool Noclobber { get; set; }
    /// <summary>
    /// Gets the <c>declare</c> attributes by variable name: i integer, r readonly, l/u lower/upper case, n nameref, x exported.
    /// </summary>
    internal Dictionary<string, string> VarAttrs { get; set; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Gets how many <c>source</c> or <c>.</c> files are running, so <c>return</c> knows whether it may end one.
    /// </summary>
    internal int SourceDepth { get; set; }
    /// <summary>
    /// Gets the file descriptors 3 and up opened by <c>exec 3&gt;file</c> or <c>exec 3&lt;file</c>: each a TextWriter or a StdinBuffer.
    /// </summary>
    internal Dictionary<int, object> Fds { get; private set; } = [];
    internal List<string> DirStack { get; private set; } = [];
    internal (int Optind, int Pos) GetoptsState;
    private bool _ifsUnset;
    private int _subshell, _lineno, _lastBg, _nextPid = 4300;
    private string _lastArg = "";
    private int[] _pipeStatus = [];
    private List<string> _funcNames = [];
    private List<string> _sources = [];
    private List<(string Name, bool File)> _errWhere = []; // Whose name starts bash's own errors: a script file, bash -c, or a function's origin.
    private Dictionary<string, string> _funcWhere = [];

    /// <summary>
    /// Gets bash's prefix for its own errors: "bash: line 3: ", "./s.sh: line 2: ", or "environment: line 1: " in a
    /// function defined in a bash -c string.
    /// </summary>
    internal string ErrPrefix => $"{(this._errWhere.Count > 0 ? this._errWhere[^1].Name : "bash")}: line {Math.Max(this._lineno, 1)}: ";
    private string _arg0 = "bash";
    /// <summary>
    /// Gets the functions marked with <c>export -f name</c>, which a child bash (bash -c, a script) also gets.
    /// </summary>
    internal HashSet<string> ExportedFunctions { get; private set; } = [];
    private Dictionary<int, int> _jobs = [];
    private DateTime _secondsBase;
    private DateTime? _virtualNow, _virtualDeadline;
    private ulong? _random;

    /// <summary>
    /// Gets the names set with <c>shopt -s</c>, such as nullglob, dotglob and globstar.
    /// </summary>
    internal HashSet<string> Shopts { get; private set; } =
        ["cmdhist", "complete_fullquote", "extquote", "force_fignore", "globasciiranges", "globskipdots", "hostcomplete", "interactive_comments", "patsub_replacement", "progcomp", "promptvars", "sourcepath"];
    /// <summary>
    /// Gets the traps by signal name. Only EXIT runs; it fires when the tool call (or script) ends.
    /// </summary>
    internal Dictionary<string, string> Traps { get; private set; } = [];

    /// <summary>
    /// Gets the recording in progress (<see cref="StartRecording"/>), to which every <see cref="RunAsync(string, CancellationToken)"/> call is added.
    /// </summary>
    public ShellRecorder? Recorder { get; internal set; }

    /// <summary>
    /// Gets the web access in force (<see cref="AllowWeb(WebPolicy)"/>), or <see langword="null"/> for no network.
    /// </summary>
    internal WebSession? Web { get; private set; }

    /// <summary>
    /// The outside sources shown as directories (<see cref="MountAsync(string, IMountSource, MountMode, CancellationToken)"/>).
    /// </summary>
    private readonly MountManager _mounts;
    internal MountManager MountTable => this._mounts;

    // An upper bound on the characters that variables, aliases and traps hold, recounted exactly whenever it passes the limit.
    private long _variableChars;
    private long _historyChars;

    /// <summary>
    /// Gets an estimate of the memory the machine holds between calls: its files and variables, at two bytes per character.
    /// </summary>
    /// <remarks>
    /// The variable count is an upper bound, so this may overstate. Topwater.Mcp.Server admits machines by it.
    /// </remarks>
    internal long AccountedBytes => 2 * (this.Fs.UsedBytes + this._variableChars);

    private bool _inErrTrap, _inDebugTrap;

    /// <summary>
    /// Gets how many loops are running; <c>break</c> outside any loop is a warning, not an error.
    /// </summary>
    internal int LoopDepth { get; private set; }

    private long _totalIterations;
    private int _deadlineReads;
    private int _scriptDepth;
    private const int MaxScriptDepth = 100; // Scripts, sourced files and #! hand-offs, nested.

    private DateTime _callDeadline = DateTime.MaxValue;
    private CancellationTokenSource? _callBudget;

    /// <summary>
    /// Gets the shell's effect approvals (<see cref="ShellOptions.EffectApprover"/>).
    /// </summary>
    internal EffectGate Effects { get; }

    /// <summary>
    /// Gets the shell's labels (<see cref="ShellOptions.Labels"/>), or <see langword="null"/> when they are off.
    /// </summary>
    internal LabelFlow? Labels { get; }

    /// <summary>
    /// Gets the session label: the join of everything the tool output has shown the model so far, which every call's
    /// command text carries, since the model may retype what it saw.
    /// </summary>
    /// <remarks>
    /// It only rises; restoring a snapshot sets it to the snapshot's. With labels off it stays trusted and public. See
    /// docs/labels.md.
    /// </remarks>
    [Experimental("TW006")]
    public DataLabel SessionLabel => DataLabel.FromBits(this.Labels?.Session.Bits ?? 0);

    /// <summary>
    /// Gets the shell's audit chain (<see cref="ShellOptions.Audit"/>), or <see langword="null"/> when it is off.
    /// </summary>
    internal AuditTrail? AuditTrail { get; }

    /// <summary>
    /// Gets the id of this shell's audit chain, which every record it writes carries; or <see langword="null"/> when
    /// <see cref="ShellOptions.Audit"/> is not set. Each shell, a fork included, starts its own chain.
    /// </summary>
    [Experimental("TW007")]
    public string? AuditChain => this.AuditTrail?.ChainId;

    /// <summary>
    /// Gets the MAC of the newest audit record this shell wrote (64 zeros before the first), or <see langword="null"/> when
    /// <see cref="ShellOptions.Audit"/> is not set.
    /// </summary>
    /// <remarks>
    /// Store it where the log's writer can't change it: a log whose last records were removed still verifies, but its head
    /// in <see cref="AuditVerification.Heads"/> is then older than this one.
    /// </remarks>
    [Experimental("TW007")]
    public string? AuditHead => this.AuditTrail?.Head;

    /// <summary>
    /// Gets the running call's telemetry span, while a listener wants it.
    /// </summary>
    internal Activity? CallActivity => this._callActivity;

    /// <summary>
    /// Gets the mount that holds a machine path, or <see langword="null"/>.
    /// </summary>
    internal MountPoint? MountFor(string path) => this._mounts.Items.Count == 0 ? null : this._mounts.Find(path);

    // The variables the shell itself created. Anything else in Environment came from the host and is exported.
    private HashSet<string> _unexported = new(StringComparer.Ordinal);

    private int _arithDepth;
    private int _paramDepth;
    private long _paramChars;

    private readonly Dictionary<(string, bool), Word> _paramWords = [];

    /// <summary>
    /// Gets or sets the current working directory.
    /// </summary>
    /// <exception cref="ShellException">The value set is not a directory.</exception>
    public string Cwd
    {
        get => this._cwd;
        set
        {
            var abs = this.ResolvePath(value);
            if (!this.Fs.IsDirectory(abs))
            {
                throw new ShellException($"{value}: No such file or directory");
            }

            this._cwd = abs;
            this.Environment["PWD"] = abs;
        }
    }

    /// <summary>
    /// Resolves <paramref name="path"/> against the current working directory.
    /// </summary>
    /// <remarks>
    /// ".." goes up from where the path really is, past symbolic links, as the kernel resolves it.
    /// </remarks>
    /// <param name="path">The path to resolve, absolute or relative.</param>
    /// <returns>The absolute path.</returns>
    public string ResolvePath(string path) => this.Fs.NormalizePhysical(this._cwd, path);

    // ---------- clock and random ----------

    /// <summary>
    /// Gets the machine's time (UTC): the virtual clock when <see cref="ShellOptions.StartTime"/> is set, otherwise the host's.
    /// </summary>
    internal DateTime Now => this._virtualNow ?? DateTime.UtcNow;
    internal DateTimeOffset NowUtc => new(DateTime.SpecifyKind(this.Now, DateTimeKind.Utc));

    /// <summary>
    /// Implements <c>sleep</c>: waits, or on the virtual clock just moves time on (up to the deadline of an enclosing
    /// <c>timeout</c>, which then fires).
    /// </summary>
    internal Task SleepAsync(TimeSpan duration, CancellationToken ct)
    {
        if (this._virtualNow is not { } now)
        {
            return Task.Delay(duration, ct);
        }

        if (this._virtualDeadline is { } deadline && now + duration >= deadline) { this._virtualNow = deadline; throw new VirtualTimeout(); }
        this._virtualNow = now + duration;
        return Task.CompletedTask;
    }

    /// <summary>
    /// Implements <c>timeout</c>: runs <paramref name="body"/>, measuring the limit in virtual time on the virtual clock.
    /// </summary>
    /// <returns>The body's exit code, or <see langword="null"/> if it timed out.</returns>
    internal async Task<int?> WithVirtualTimeoutAsync(TimeSpan limit, Func<Task<int>> body)
    {
        if (this._virtualNow is not { } now)
        {
            return await body().ConfigureAwait(false);
        }

        var saved = this._virtualDeadline;
        var mine = now + limit;
        if (saved is null || mine < saved)
        {
            this._virtualDeadline = mine;
        }

        try { return await body().ConfigureAwait(false); }
        catch (VirtualTimeout) when (this._virtualNow >= mine) { return null; }
        finally { this._virtualDeadline = saved; }
    }

    private sealed class VirtualTimeout : OperationCanceledException;

    /// <summary>
    /// Starts measuring how long something takes. On the virtual clock it measures the virtual time that passed (only
    /// <c>sleep</c> moves it).
    /// </summary>
    internal Func<TimeSpan> StartTimer()
    {
        if (this._virtualNow is null) { var sw = System.Diagnostics.Stopwatch.StartNew(); return () => sw.Elapsed; }
        var start = this.Now;
        return () => this.Now - start;
    }

    /// <summary>
    /// Returns a random number in [0, max), from the seeded generator (splitmix64, so its state fits in a snapshot) or the
    /// shared one.
    /// </summary>
    internal int NextRandom(int max)
    {
        if (this._random is not { } state)
        {
            return Random.Shared.Next(max);
        }

        state += 0x9E3779B97F4A7C15;
        this._random = state;
        ulong z = state;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EB;
        return (int)((z ^ (z >> 31)) % (ulong)max);
    }

    // ---------- registration ----------

    /// <summary>
    /// Adds a command, or replaces the one with the same name, and gives it a program file in /usr/bin and /bin.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <param name="handler">The code that runs the command.</param>
    /// <param name="description">The one-line summary that <c>help</c> shows.</param>
    /// <param name="usage">The text <c>--help</c> prints, or <see langword="null"/> for a default made from the summary.</param>
    /// <returns>This shell, for chaining.</returns>
    public Shell Register(string name, CommandHandler handler, string description = "", string? usage = null)
    {
        // Built-ins take their summary and help from spec/ (Generated/CommandSpec.g.cs).
        if (this._builtinNames is null && description == "" && usage is null && CommandSpec.Commands.TryGetValue(name, out var spec))
        {
            (description, usage) = (spec.Summary, spec.Help);
        }

        this._commands[name] = new RegisteredCommand(name, description, usage, handler);
        this._builtinNames?.Remove(name); // An app command that replaces a built-in handles its own --help and --version.
        this.WriteProgramFile(name);
        return this;
    }

    private void WriteProgramFile(string name)
    {
        bool shellOnly = CommandSpec.Commands.TryGetValue(name, out var spec) && !spec.ProgramFile && (this._builtinNames is null || this._builtinNames.Contains(name));
        if (shellOnly || name.Contains('/') || name is "." or ".." or ":" || !this.Fs.IsDirectory("/usr/bin"))
        {
            return;
        }

        using var _ = this.Fs.AsRoot();
        foreach (var dir in new[] { "/usr/bin/", "/bin/" })
        {
            if (!this.Fs.IsDirectory(dir))
            {
                continue;
            }

            this.Fs.WriteAllText(dir + name, ExecutableStub);
            this.Fs.Chmod(dir + name, Oct("755"));
            this.Fs.SetModified(dir + name, this.InstalledAt);
            // shortcut: a stub is 16 bytes but reports a plausible program size, so `wc -c` on it would disagree.
            this.Fs.SetReportedSize(dir + name, 14_000 + (uint)name.Aggregate(17, (h, c) => h * 31 + c) % 180_000 / 8 * 8);
            this.Fs.SetModified(dir, this.InstalledAt);
        }
    }

    /// <summary>
    /// After a restore, makes the program files match exactly this shell's commands, since the snapshot may come from a
    /// shell with other commands.
    /// </summary>
    private void SyncProgramFiles()
    {
        using var _ = this.Fs.AsRoot();
        foreach (var dir in new[] { "/usr/bin/", "/bin/" })
        {
            if (this.Fs.IsDirectory(dir))
            {
                foreach (var name in this.Fs.List(dir))
                {
                    if (!this._commands.ContainsKey(name) && this.Fs.IsFile(dir + name) && this.Fs.ReadAllText(dir + name) == ExecutableStub)
                    {
                        this.Fs.Delete(dir + name);
                    }
                }
            }
        }

        foreach (var name in this._commands.Keys)
        {
            if (!this.Fs.IsFile("/usr/bin/" + name))
            {
                this.WriteProgramFile(name);
            }
        }
    }

    /// <summary>
    /// Adds a synchronous command; see <see cref="Register(string, CommandHandler, string, string?)"/>.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <param name="handler">The code that runs the command and returns its exit code.</param>
    /// <param name="description">The one-line summary that <c>help</c> shows.</param>
    /// <param name="usage">The text <c>--help</c> prints, or <see langword="null"/> for a default made from the summary.</param>
    /// <returns>This shell, for chaining.</returns>
    public Shell Register(string name, Func<CommandContext, int> handler, string description = "", string? usage = null) =>
        this.Register(name, ctx => Task.FromResult(handler(ctx)), description, usage);

    /// <summary>
    /// Registers every <c>[Command]</c> method on <paramref name="target"/>.
    /// </summary>
    /// <param name="target">The object whose instance methods to register, or a <see cref="Type"/> to register its static methods.</param>
    /// <returns>This shell, for chaining.</returns>
    public Shell Register(object target)
    {
        AttributeBinder.Register(this, target);
        return this;
    }

    /// <summary>
    /// Registers <paramref name="handler"/> and returns an action that puts back the command it replaced (or unregisters the
    /// name when there was none), unless something else has been registered under the name since. HostCommand.Dispose uses it.
    /// </summary>
    internal Action RegisterReplacing(string name, CommandHandler handler, string description)
    {
        this._commands.TryGetValue(name, out var previous);
        bool builtin = this._builtinNames?.Contains(name) == true;
        this.Register(name, handler, description);
        return () =>
        {
            if (!this._commands.TryGetValue(name, out var now) || now.Handler != handler)
            {
                return;
            }

            if (previous is null) { this.Unregister(name); return; }
            this._commands[name] = previous;
            if (builtin)
            {
                this._builtinNames!.Add(name);
            }
        };
    }

    /// <summary>
    /// Lets the agent's <c>curl</c> and <c>wget</c> reach the hosts in <paramref name="policy"/>, over https unless it allows http.
    /// </summary>
    /// <remarks>
    /// Every URL and redirect is checked against the policy. Names are resolved once; private, loopback, link-local and other
    /// internal addresses are refused; and the connection goes to the address that was checked. A fork does not inherit it.
    /// </remarks>
    /// <param name="policy">The hosts and schemes the agent may reach.</param>
    /// <returns>This shell, for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// The policy is not valid, or it lists <see cref="WebPolicy.ApprovalMethods"/> and <see cref="ShellOptions.EffectApprover"/> is
    /// not set.
    /// </exception>
    public Shell AllowWeb(WebPolicy policy)
    {
        var session = new WebSession(policy);
        if (policy.ApprovalMethods.Count > 0 && this.Options.EffectApprover is null)
        {
            throw new ArgumentException("ApprovalMethods needs ShellOptions.EffectApprover", nameof(policy));
        }

        this.AllowWeb(session);
        return this;
    }

    internal void AllowWeb(WebSession session)
    {
        session.Effects = this.Effects;
        session.Labels = this.Labels;
        this.Web = session;
    }

    /// <summary>
    /// Shows <paramref name="source"/> as the directory <paramref name="path"/> (docs/mounts.md).
    /// </summary>
    /// <remarks>
    /// The mount point must be missing or an empty directory, outside any other mount. The source is listed before the method
    /// returns, so a bad credential fails here, in your code.
    /// </remarks>
    /// <param name="path">The mount point.</param>
    /// <param name="source">The outside source to show.</param>
    /// <param name="mode">
    /// Read-only, staged (a change set you apply) or live (changes applied after every command).
    /// </param>
    /// <param name="cancellationToken">A token that cancels the first listing.</param>
    /// <returns>A task that completes when the source is mounted.</returns>
    public Task MountAsync(string path, IMountSource source, MountMode mode = MountMode.ReadOnly, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this._mounts.MountAsync(path, source, mode, cancellationToken));

    /// <summary>
    /// Shows <paramref name="source"/> as the directory <paramref name="path"/>, with the mode and labels in
    /// <paramref name="options"/> (docs/mounts.md, docs/labels.md).
    /// </summary>
    /// <remarks>
    /// Everything the source lists and holds gets <see cref="MountOptions.Label"/>, and so does a mount of the same source
    /// (type and id) restored from a snapshot, at whatever path. The agent's writes into the mount are checked against
    /// <see cref="MountOptions.Accepts"/> as they happen.
    /// </remarks>
    /// <param name="path">The mount point.</param>
    /// <param name="source">The outside source to show.</param>
    /// <param name="options">The mode and the labels.</param>
    /// <param name="cancellationToken">A token that cancels the first listing.</param>
    /// <returns>A task that completes when the source is mounted.</returns>
    [Experimental("TW006")]
    public Task MountAsync(string path, IMountSource source, MountOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        byte label = options.Label.Bits;
        byte accepts = options.Accepts?.Bits ?? label;
        return OffContext.Run(() => this._mounts.MountAsync(path, source, options.Mode, cancellationToken, ((byte)(label | accepts), accepts), options.Description));
    }

    /// <summary>
    /// Removes a mount and its pending changes. The mount point stays as an empty directory.
    /// </summary>
    /// <param name="path">The mount point.</param>
    public void Unmount(string path) => this._mounts.Unmount(path);

    /// <summary>
    /// Gets every mount: its path, mode, source type and id, and why it is unavailable.
    /// </summary>
    public IReadOnlyList<MountInfo> Mounts => [.. this._mounts.Items.Select(m => m.Info())];

    /// <summary>
    /// Gets the changes that would make a staged or live mount's source match its files.
    /// </summary>
    /// <param name="path">The mount point.</param>
    /// <returns>
    /// The changes in an order that applies one after another, each with the source's <see cref="MountChange.Note"/> for you
    /// (never shown to the agent).
    /// </returns>
    public IReadOnlyList<MountChange> PendingChanges(string path) => this._mounts.Pending(path);

    /// <summary>
    /// Applies the pending changes, or the ones given (from <see cref="PendingChanges"/>), in order, stopping at the first
    /// conflict or failure.
    /// </summary>
    /// <remarks>
    /// The call time limit does not bound this method. <paramref name="cancellationToken"/> stops it between changes and
    /// cancels the source call in progress; the changes applied before that stay applied.
    /// </remarks>
    /// <param name="path">The mount point.</param>
    /// <param name="changes">The changes to apply, or <see langword="null"/> for all the pending ones.</param>
    /// <param name="cancellationToken">A token that stops the work between changes.</param>
    /// <returns>What was applied, and the change that failed, if any.</returns>
    public Task<MountApplyResult> ApplyChangesAsync(string path, IEnumerable<MountChange>? changes = null, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => this._mounts.ApplyAsync(path, changes, cancellationToken));

    /// <summary>
    /// Drops a mount's pending changes, and the ones a loaded snapshot brought, so its files are the source's again.
    /// </summary>
    /// <param name="path">The mount point.</param>
    public void DiscardChanges(string path) => this._mounts.Discard(path);

    /// <summary>
    /// Gets the changes that a snapshot loaded from a file brought for this mount. They are as untrusted as the file: they are
    /// not in the files and are never applied until <see cref="AcceptSnapshotChangesAsync"/> is called.
    /// </summary>
    /// <param name="path">The mount point.</param>
    /// <returns>The changes the snapshot brought.</returns>
    public IReadOnlyList<MountChange> SnapshotChanges(string path) => [.. this._mounts.Get(path).Held];

    /// <summary>
    /// Puts a loaded snapshot's changes into the mount's files, where they become pending changes like the agent's.
    /// </summary>
    /// <param name="path">The mount point.</param>
    /// <param name="cancellationToken">A token that cancels the work.</param>
    /// <returns>A task that completes when the changes are in the files.</returns>
    public Task AcceptSnapshotChangesAsync(string path, CancellationToken cancellationToken = default) => OffContext.Run(() => this._mounts.AcceptAsync(path, cancellationToken));

    /// <summary>
    /// Lists the source again, keeping the pending changes.
    /// </summary>
    /// <param name="path">The mount point.</param>
    /// <param name="cancellationToken">A token that cancels the listing.</param>
    /// <returns>A task that completes when the listing is done.</returns>
    public Task RefreshMountAsync(string path, CancellationToken cancellationToken = default) => OffContext.Run(() => this._mounts.RefreshAsync(path, cancellationToken));

    /// <summary>
    /// Removes a command and its program file.
    /// </summary>
    /// <param name="name">The command's name.</param>
    /// <returns><see langword="true"/> if the command was removed; <see langword="false"/> if there was no such command.</returns>
    public bool Unregister(string name)
    {
        using (this.Fs.AsRoot())
        {
            foreach (var dir in new[] { "/usr/bin/", "/bin/" })
            {
                if (this.Fs.IsFile(dir + name))
                {
                    this.Fs.Delete(dir + name);
                }
            }
        }

        return this._commands.Remove(name);
    }

    // ---------- run ----------

    /// <summary>
    /// The lock that every tool entry point (BashTool, Topwater.AI, Topwater.Agents, the MCP server) takes, so their calls
    /// on this shell run one at a time.
    /// </summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>
    /// The gates the current flow holds, innermost first.
    /// </summary>
    private static readonly AsyncLocal<GateHold?> s_gateHolds = new();

    private sealed class GateHold(Shell shell, GateHold? outer)
    {
        public Shell Shell { get; } = shell;
        public GateHold? Outer { get; } = outer;
        public volatile bool Active = true;
    }

    /// <summary>
    /// Runs <paramref name="work"/> while holding this shell's tool lock, after the calls already waiting for it.
    /// </summary>
    /// <remarks>
    /// Re-entrant: work that already holds the lock (a command whose handler calls back into the same shell's tools) runs
    /// at once instead of waiting for itself.
    /// </remarks>
    /// <param name="work">The work to run.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the lock.</param>
    /// <returns>What <paramref name="work"/> returns.</returns>
    internal async Task<T> RunGatedAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        for (var hold = s_gateHolds.Value; hold is not null; hold = hold.Outer)
        {
            if (hold.Shell == this && hold.Active)
            {
                return await work().ConfigureAwait(false);
            }
        }

        await this._gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var mine = new GateHold(this, s_gateHolds.Value);
        s_gateHolds.Value = mine;
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            // Inactive, so work this call started but left running can't pass the lock later.
            mine.Active = false;
            this._gate.Release();
        }
    }

    /// <summary>
    /// Runs a host tool's work on the machine under the call lock, as <see cref="RunGatedAsync{T}"/> does, and writes it an
    /// audit record when <see cref="ShellOptions.Audit"/> is on: the tool's name in <c>tool</c> and <paramref name="action"/>
    /// in place of the command line.
    /// </summary>
    /// <param name="tool">The tool's name, such as <c>file_store</c> or <c>apply_mount_changes</c>.</param>
    /// <param name="action">What the tool does, such as its name and path; recorded like a command line.</param>
    /// <param name="work">The work. A string result is recorded as the call's output; an exception as exit 1.</param>
    /// <param name="cancellationToken">A token that cancels the wait for the lock.</param>
    /// <param name="exitOf">The exit code to record for a result; 0 when not given.</param>
    /// <param name="whenRefused">The result to return instead of throwing when the audit log refuses the work.</param>
    /// <exception cref="IOException">The last audit record didn't reach the sink, <see cref="AuditOptions.StopOnSinkFailure"/> is set and <paramref name="whenRefused"/> isn't given.</exception>
    internal Task<T> RunAuditedAsync<T>(string tool, string action, Func<Task<T>> work, CancellationToken cancellationToken, Func<T, int>? exitOf = null, Func<T>? whenRefused = null)
    {
        if (this.AuditTrail is not { } audit)
        {
            return this.RunGatedAsync(work, cancellationToken);
        }

        return this.RunGatedAsync(async () =>
        {
            audit.Begin();
            ShellResult? result = null;
            bool refused = audit.Refusing;
            try
            {
                if (refused)
                {
                    result = new ShellResult("", "the host's audit log is unavailable\n", 1);
                    return whenRefused is not null
                        ? whenRefused()
                        : throw new IOException("The host's audit log is unavailable, so this was not done; retrying will not help until the host fixes it.");
                }

                T value = await work().ConfigureAwait(false);
                result = new ShellResult(value as string ?? "", "", exitOf?.Invoke(value) ?? 0);
                return value;
            }
            catch (Exception e) when (!refused && e is not OperationCanceledException)
            {
                result = new ShellResult("", e.Message + "\n", 1);
                throw;
            }
            finally
            {
                if (audit.End(action, result, null, null, refused, [], tool) is { } failed)
                {
                    this.ReportHostError(failed);
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Runs one command line, as the bash tool does.
    /// </summary>
    /// <remarks>
    /// Files, variables and the working directory carry over to the next call. A command that hits a limit ends with a result,
    /// not an exception.
    /// </remarks>
    /// <param name="commandLine">The command line to run.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The call's standard output, standard error and exit code.</returns>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<ShellResult> RunAsync(string commandLine, CancellationToken cancellationToken = default) =>
        OffContext.Run(() => TelemetryEnabled ? this.RunObservedAsync(commandLine, cancellationToken) : this.RunRecordedAsync(commandLine, cancellationToken));

    /// <summary>
    /// Runs one command line with <paramref name="stdin"/> as its standard input, as <c>printf ... | bash -c</c> would.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The bytes may be anything, binary included; commands read them as they read a pipe or a file. They come from the host,
    /// so they are trusted and public data; give untrusted or private bytes their label with the overload that takes one. The
    /// audit trail records the command line, not the input.
    /// </para>
    /// <para>
    /// The cancellation token has no default, so that <c>RunAsync(commandLine, default)</c> still means the overload
    /// without input.
    /// </para>
    /// </remarks>
    /// <param name="commandLine">The command line to run.</param>
    /// <param name="stdin">The call's standard input, at most <see cref="ShellOptions.MaxStringBytes"/> bytes.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The call's standard output, standard error and exit code.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stdin"/> is longer than <see cref="ShellOptions.MaxStringBytes"/>.</exception>
    /// <exception cref="InvalidOperationException">
    /// The shell is recording (<see cref="StartRecording"/>): a recording holds command lines only, so the call could not be replayed.
    /// </exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    public Task<ShellResult> RunAsync(string commandLine, ReadOnlyMemory<byte> stdin, CancellationToken cancellationToken) =>
        this.RunWithInputAsync(commandLine, stdin, 0, cancellationToken);

    /// <summary>
    /// Runs one command line with <paramref name="stdin"/> as its standard input, labeled <paramref name="stdinLabel"/> (see
    /// <see cref="LabelOptions"/>): with labels on, what reads it carries that label, as data read from a labeled file does.
    /// </summary>
    /// <remarks>
    /// The same as <see cref="RunAsync(string, ReadOnlyMemory{byte}, CancellationToken)"/> otherwise. With labels off the label
    /// changes nothing.
    /// </remarks>
    /// <param name="commandLine">The command line to run.</param>
    /// <param name="stdin">The call's standard input, at most <see cref="ShellOptions.MaxStringBytes"/> bytes.</param>
    /// <param name="stdinLabel">The input's label, such as <see cref="DataLabel.Untrusted"/> for bytes from a web page.</param>
    /// <param name="cancellationToken">A token that cancels the call.</param>
    /// <returns>The call's standard output, standard error and exit code.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="stdin"/> is longer than <see cref="ShellOptions.MaxStringBytes"/>.</exception>
    /// <exception cref="InvalidOperationException">The shell is recording (<see cref="StartRecording"/>).</exception>
    /// <exception cref="OperationCanceledException"><paramref name="cancellationToken"/> was canceled.</exception>
    [Experimental("TW006")]
    public Task<ShellResult> RunAsync(string commandLine, ReadOnlyMemory<byte> stdin, DataLabel stdinLabel, CancellationToken cancellationToken) =>
        this.RunWithInputAsync(commandLine, stdin, stdinLabel.Bits, cancellationToken);

    private Task<ShellResult> RunWithInputAsync(string commandLine, ReadOnlyMemory<byte> stdin, byte label, CancellationToken cancellationToken)
    {
        if (stdin.Length > this.Options.MaxStringBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(stdin), $"The input is {stdin.Length} bytes; the limit is {this.Options.MaxStringBytes} (ShellOptions.MaxStringBytes).");
        }

        if (this.Recorder is not null && !stdin.IsEmpty)
        {
            throw new InvalidOperationException("A recording holds command lines only, so a call with standard input can't be recorded.");
        }

        var input = new StdinBuffer(ByteText.Decode(stdin.ToArray())) { Label = Taint.Of(label, "the call's standard input") };
        return OffContext.Run(() => TelemetryEnabled ? this.RunObservedAsync(commandLine, cancellationToken, input) : this.RunRecordedAsync(commandLine, cancellationToken, input));
    }

    /// <summary>
    /// Gets whether anyone listens; this check is all that telemetry costs a call when nobody does.
    /// </summary>
    internal static bool TelemetryEnabled => s_activitySource.HasListeners() || s_callDuration.Enabled || s_limitHits.Enabled;

    // Telemetry: the span and metric names follow the OpenTelemetry GenAI conventions for executing a tool, and the rest are
    // under topwater.shell. Nothing here runs unless a listener is attached (docs/telemetry.md).
    private const string TelemetryName = "Topwater";
    private static readonly string? s_version = typeof(Shell).Assembly.GetName().Version?.ToString();
    private static readonly ActivitySource s_activitySource = new(TelemetryName, s_version);
    private static readonly Meter s_meter = new(TelemetryName, s_version);
    private static readonly Histogram<double> s_callDuration = s_meter.CreateHistogram<double>(
        "gen_ai.execute_tool.duration", "s", "How long one Shell.RunAsync call took."
#if NET9_0_OR_GREATER
        , advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30, 60] }
#endif
        );
    private static readonly Counter<long> s_limitHits = s_meter.CreateCounter<long>(
        "topwater.shell.limit_hits", "{hit}", "Calls a safety limit stopped, by topwater.shell.limit.");
    private static readonly KeyValuePair<string, object?>[] s_spanTags =
        [new("gen_ai.operation.name", "execute_tool"), new("gen_ai.tool.name", BashTool.Name), new("gen_ai.tool.type", "function")];

    /// <summary>
    /// The running call's span, while a listener wants it.
    /// </summary>
    private Activity? _callActivity;
    /// <summary>
    /// Which limit stopped the running call.
    /// </summary>
    private string? _callLimit;
    /// <summary>
    /// The type of the interpreter bug that ended the running call.
    /// </summary>
    private string? _callFault;

    private async Task<ShellResult> RunObservedAsync(string commandLine, CancellationToken cancellationToken, StdinBuffer? stdin = null)
    {
        long started = Stopwatch.GetTimestamp();
        using var activity = s_activitySource.StartActivity(ActivityKind.Internal, tags: s_spanTags, name: "execute_tool " + BashTool.Name);
        this._callActivity = activity;
        this._callLimit = this._callFault = null;
        string? errorType = null;
        try
        {
            var result = await this.RunRecordedAsync(commandLine, cancellationToken, stdin).ConfigureAwait(false);
            errorType = this._callLimit ?? this._callFault;
            if (activity is { IsAllDataRequested: true })
            {
                activity.SetTag("process.exit.code", result.ExitCode);
                activity.SetTag("topwater.shell.command.size", Encoding.UTF8.GetByteCount(commandLine));
                activity.SetTag("topwater.shell.stdout.size", Encoding.UTF8.GetByteCount(result.Stdout));
                activity.SetTag("topwater.shell.stderr.size", Encoding.UTF8.GetByteCount(result.Stderr));
                if (this._callLimit is { } limit)
                {
                    activity.SetTag("topwater.shell.limit", limit);
                    activity.AddEvent(new("topwater.shell.limit", tags: new() { ["topwater.shell.limit"] = limit }));
                }

                if (result.Stdout.Length > ShellResult.DefaultMaxChars || result.Stderr.Length > ShellResult.DefaultMaxChars / 6)
                {
                    this.NoteTruncated("tool_output");
                }

                if (this.Options.EnableSensitiveTelemetryData)
                {
                    activity.SetTag("gen_ai.tool.call.arguments", commandLine);
                    activity.SetTag("gen_ai.tool.call.result", result.ToShownText());
                }
            }

            return result;
        }
        catch (Exception e)
        {
            errorType = e.GetType().FullName;
            throw;
        }
        finally
        {
            this._callActivity = null;
            if (errorType is not null)
            {
                activity?.SetTag("error.type", errorType);
                activity?.SetStatus(ActivityStatusCode.Error);
            }

            if (s_callDuration.Enabled)
            {
                var tool = new KeyValuePair<string, object?>("gen_ai.tool.name", BashTool.Name);
                double seconds = Stopwatch.GetElapsedTime(started).TotalSeconds;
                if (errorType is null)
                {
                    s_callDuration.Record(seconds, tool);
                }
                else
                {
                    s_callDuration.Record(seconds, tool, new("error.type", errorType));
                }
            }

            if (this._callLimit is { } hit)
            {
                s_limitHits.Add(1, new KeyValuePair<string, object?>("topwater.shell.limit", hit));
            }
        }
    }

    /// <summary>
    /// Adds a topwater.shell.truncated event to the running call's span, saying that <paramref name="by"/> cut something short.
    /// </summary>
    internal void NoteTruncated(string by) =>
        this._callActivity?.AddEvent(new("topwater.shell.truncated", tags: new() { ["topwater.shell.truncated.by"] = by }));

    /// <summary>
    /// Hands the host the error that the model was only told about in general terms (<see cref="ShellOptions.OnHostError"/>).
    /// </summary>
    internal void ReportHostError(Exception e)
    {
        try
        {
            this.Options.OnHostError?.Invoke(e);
        }
        catch (Exception)
        {
            // The host's handler must not change what the agent sees.
        }
    }

    private async Task<ShellResult> RunRecordedAsync(string commandLine, CancellationToken cancellationToken, StdinBuffer? stdin = null)
    {
        // A call run inside a running one (an approver or command handler re-entering the shell) must leave the outer
        // call's time limit, request count and refusals as they were.
        var outer = this._callBudget is null ? null : new OuterCall(this._callBudget, this._callDeadline, this.Web?.SaveCall(), this.Effects.SaveCall());
        var audit = this.AuditTrail;
        var outerLimit = (this._callLimit, this._callFault);
        ShellResult? result = null;
        List<WebExchange>? web = null;
        bool refused = false;
        try
        {
            if (audit is not null)
            {
                audit.Begin();
                this._callLimit = this._callFault = null;
            }

            if (audit is { Refusing: true })
            {
                // The last record didn't reach the sink: nothing runs until one does (AuditOptions.StopOnSinkFailure).
                refused = true;
                web = [];
                return result = new ShellResult("", "bash: the host's audit log is unavailable, so this command was not run; retrying will not help until the host fixes it\n", 1);
            }

            if (this.Recorder is not { } recorder)
            {
                result = await this.RunCallAsync(commandLine, cancellationToken, stdin).ConfigureAwait(false);
                return result;
            }

            var started = this.NowUtc;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            result = await this.RunCallAsync(commandLine, cancellationToken, stdin).ConfigureAwait(false);
            web = audit is null ? null : this.Web?.SaveCall().Log; // Before the recorder takes the log.
            recorder.Add(commandLine, result, watch.Elapsed, started, this.Web?.TakeLog(), this._mounts.TakeLog());
            return result;
        }
        finally
        {
            if (audit is not null)
            {
                if (audit.End(commandLine, result, this._callLimit, this._callFault, refused, web ?? this.Web?.SaveCall().Log) is { } failed)
                {
                    this.ReportHostError(failed);
                }

                if (outer is not null)
                {
                    (this._callLimit, this._callFault) = outerLimit; // A call inside a call doesn't hand the outer one its limit.
                }
            }

            if (outer is not null)
            {
                (this._callBudget, this._callDeadline) = (outer.Budget, outer.Deadline);
                if (outer.Web is { } outerWeb)
                {
                    this.Web?.RestoreCall(outerWeb);
                }

                this.Effects.RestoreCall(outer.Refused);
            }
        }
    }

    private sealed record OuterCall(CancellationTokenSource Budget, DateTime Deadline, (int, List<WebExchange>)? Web, Dictionary<string, string?> Refused);

    private async Task<ShellResult> RunCallAsync(string commandLine, CancellationToken cancellationToken, StdinBuffer? stdin = null)
    {
        this.AddHistory(commandLine);
        var stdout = new CappedWriter(this);
        var stderr = new CappedWriter(this);
        int code;
        string? trailer = null;
        var previousUser = this.Fs.RunAs;
        bool nested = this._callBudget is not null; // A call inside a call goes back to its caller, not to the model.
        this._totalIterations = this._scriptDepth = this._lineno = this._deadlineReads = 0; // Each call is a new bash -c, so its lines count from 1.
        if (!nested)
        {
            this._budget = new CallBudget(this);
        }

        this.Web?.BeginCall();
        this.Effects.BeginCall();
        this.Labels?.BeginCall();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(this.Options.MaxCallDuration);
        this._callBudget = budget;
        this._callDeadline = this.Options.MaxCallDuration < TimeSpan.FromDays(365) ? DateTime.UtcNow + this.Options.MaxCallDuration : DateTime.MaxValue;
        var callToken = budget.Token; // Everything below, built-ins included, sees the call's time limit.
        this.Fs.RunAs = this.Options.User; // The agent's commands run as a regular user.
        var io = new Io(stdin ?? new StdinBuffer(""), new SwitchWriter(stdout), new SwitchWriter(stderr));
        try
        {
            // shortcut: EXIT traps fire when the tool call ends (like `set -e`, they last one call), not at logout.
            try
            {
                if (this._mounts.Items.Count > 0)
                {
                    await this._mounts.PrepareAsync().ConfigureAwait(false);
                }

                code = await this.ExecTopLevelAsync(Parser.Parse(commandLine), io, callToken).ConfigureAwait(false);
            }
            finally
            {
                await this.RunExitTrapAsync(io, callToken).ConfigureAwait(false);
                if (this._mounts.Items.Count > 0 && DateTime.UtcNow < this._callDeadline)
                {
                    await this._mounts.SettleAsync(io.Err).ConfigureAwait(false);
                }
            }
        }
        catch (ParseException e) { stderr.GetStringBuilder().AppendLine($"bash: {e.Message}"); code = 2; }
        catch (ExitSignal e) { code = e.Code; }
        catch (ReturnSignal e) { code = e.Code; }
        catch (LoopControl) { code = 0; }
        catch (LimitExceeded e) { stderr.GetStringBuilder().AppendLine($"bash: {e.Message}"); code = 1; trailer = Stopped(e.Message); this._callLimit = e.Kind; }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            this._callLimit = "call_duration";
            code = 124; // The code `timeout` exits with.
            trailer = Stopped($"this call exceeded the {Seconds(this.Options.MaxCallDuration)} time limit; split the work into shorter calls");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) // An interpreter bug must not take down the host's agent loop.
        {
            stderr.GetStringBuilder().AppendLine($"bash: internal error: {e.GetType().Name}: {e.Message}");
            code = 1;
            this._callFault = e.GetType().FullName;
            this.ReportHostError(e);
        }
        finally
        {
            // shortcut: `set -e` and `set -o pipefail` last for one tool call, so a stray `set -e` can't poison the session.
            this.Errexit = this.Pipefail = this.Nounset = this.Noglob = this.Xtrace = this.Noclobber = false;
            this._callDeadline = DateTime.MaxValue;
            this._callBudget = null;
            this.Fds.Clear();
            this.Fs.RunAs = previousUser;
            if (this._procSubCount > 0 && this.Fs.IsDirectory("/dev/fd"))
            {
                using (this.Fs.AsRoot())
                {
                    foreach (var f in this.Fs.List("/dev/fd"))
                    {
                        this.Fs.Delete("/dev/fd/" + f, recursive: true);
                    }
                }
            }

            this._procSubCount = 0;
            if (this.Labels is { } labels)
            {
                labels.EndCall(stdout.Label, stderr.Label);
                if (labels.Blocked is { } blocked)
                {
                    trailer = $"[blocked: {blocked}]" + (trailer is null ? "" : "\n" + trailer);
                }
            }
        }
        this.LastExitCode = code;
        var result = new ShellResult(ByteText.Printable(stdout.ToString()), ByteText.Printable(stderr.ToString()), code) { Trailer = trailer };
        if (nested || this.Options.OutputOverflow is not { } overflow)
        {
            return result;
        }

        this._overflowThisCall = 0;
        var outNote = this.Overflow(overflow, result.Stdout, ShellResult.DefaultMaxChars, "out", stdout.Label);
        var errNote = this.Overflow(overflow, result.Stderr, ShellResult.StderrChars(ShellResult.DefaultMaxChars), "err", stderr.Label);
        return outNote is null && errNote is null ? result : result with { OverflowNotes = (outNote, errNote) };
    }

    // Output overflow (TW010, docs/output-overflow.md): a stream the tool output cuts is saved to a ring of files.

    /// <summary>
    /// The directory of the output overflow ring. Snapshots, forks and recordings leave it out while overflow is on.
    /// </summary>
    internal const string OverflowDir = "/tmp/.output";

    /// <summary>
    /// The files the ring holds now, oldest first.
    /// </summary>
    private readonly Queue<string> _overflowRing = new();
    private long _overflowNumber;
    /// <summary>
    /// How many of the ring's newest files the running call saved; they are never dropped to make room for its next one.
    /// </summary>
    private int _overflowThisCall;

    /// <summary>
    /// Saves a stream the tool output cuts to the next file of the ring, with the label of the output, and returns the note
    /// that names it; returns <see langword="null"/> when the stream isn't cut or can't be saved, so the plain note is shown.
    /// </summary>
    private string? Overflow(OutputOverflowOptions options, string text, int shown, string suffix, Taint label)
    {
        if (text.Length <= shown)
        {
            return null;
        }

        // Every character takes at least one byte, so MaxBytes characters hold all that may be saved.
        int total = Encoding.UTF8.GetByteCount(text), chars = (int)Math.Min(text.Length, options.MaxBytes);
        if (chars < text.Length && char.IsHighSurrogate(text[chars - 1]))
        {
            chars--;
        }

        var bytes = Encoding.UTF8.GetBytes(text, 0, chars);
        int saved = (int)Math.Min(bytes.Length, options.MaxBytes);
        while (saved < bytes.Length && saved > 0 && (bytes[saved] & 0xC0) == 0x80)
        {
            saved--; // Not in the middle of a character.
        }

        var previousUser = this.Fs.RunAs;
        this.Fs.RunAs = this.Options.User; // Saved as the agent would save it: only where it could write, within its disk limit.
        try
        {
            // The agent may have put something else at the path, and a mount there would send the bytes outside.
            // /tmp is checked too: a root agent could make it a link into a mount, which a path comparison wouldn't see.
            if (this._mounts.Find(OverflowDir) is not null || !this.Fs.IsDirectory("/tmp", follow: false)
                || (this.Fs.Exists(OverflowDir, follow: false) && !this.Fs.IsDirectory(OverflowDir, follow: false)))
            {
                return null;
            }

            while (this._overflowRing.Count >= options.Keep)
            {
                if (this._overflowRing.Count <= this._overflowThisCall)
                {
                    return null; // The ring holds only this call's other stream (Keep = 1): its note must stay true.
                }

                var oldest = this._overflowRing.Dequeue();
                if (this.Fs.Exists(oldest, follow: false))
                {
                    this.Fs.Delete(oldest);
                }
            }

            this.Fs.CreateDirectory(OverflowDir, parents: true);
            string path;
            do
            {
                path = $"{OverflowDir}/{++this._overflowNumber}.{suffix}";
            }
            while (this.Fs.Exists(path, follow: false));

            using (this.Labels?.As(label))
            {
                this.Fs.WriteAllBytes(path, saved == bytes.Length ? bytes : bytes[..saved]);
            }

            this._overflowRing.Enqueue(path);
            this._overflowThisCall++;
            var size = saved == total ? $"all {total} bytes are" : $"the first {saved} of {total} bytes are";
            return $"output truncated, {text.Length - shown} more characters; {size} in {path}: read it with head, grep or sed instead of running the command again";
        }
        catch (ShellException)
        {
            return null; // A full disk or a path the agent took over: the plain note, as without overflow.
        }
        finally
        {
            this.Fs.RunAs = previousUser;
        }
    }

    /// <summary>
    /// Removes the output overflow ring from a copy of the file system, for a snapshot or a fork.
    /// </summary>
    private VirtualFileSystem WithoutOverflow(VirtualFileSystem copy)
    {
        if (this.Options.OutputOverflow is not null)
        {
            using var _ = copy.AsRoot();
            if (copy.Exists(OverflowDir, follow: false))
            {
                copy.Delete(OverflowDir, recursive: true);
            }
        }

        return copy;
    }

    /// <summary>
    /// Returns whether <paramref name="path"/> is in the output overflow ring's directory while overflow is on.
    /// </summary>
    internal bool IsOverflowPath(string path) =>
        this.Options.OutputOverflow is not null && (path == OverflowDir || path.StartsWith(OverflowDir + "/", StringComparison.Ordinal));

    // ---------- limits ----------

    /// <summary>
    /// Formats a limit as messages print it: "32 MB", "512 KB" or "1000 bytes".
    /// </summary>
    internal static string Size(long bytes) => bytes % (1 << 20) == 0 ? $"{bytes >> 20} MB" : bytes % 1024 == 0 ? $"{bytes >> 10} KB" : $"{bytes} bytes";

    internal static LimitExceeded TooLarge(string what, long limit, string instead) => new($"{what} too large (limit {Size(limit)}); {instead}", "string_size");
    internal LimitExceeded TooLarge(string what, string instead) => TooLarge(what, this.Options.MaxStringBytes, instead);

    /// <summary>
    /// Charges the variable limit; called before a variable or element takes a value of <paramref name="adding"/> characters
    /// in place of one of <paramref name="replacing"/> characters.
    /// </summary>
    /// <param name="name">What is set, for the message.</param>
    /// <param name="adding">The characters of the new value.</param>
    /// <param name="replacing">The characters of the value it replaces.</param>
    /// <param name="holder">What a pipeline stage holds the value under (see <see cref="StageHolds"/>), when not <paramref name="name"/>.</param>
    /// <param name="adds">Whether the value is added under <paramref name="holder"/> (an element appended), not put in place of what is there.</param>
    internal void ChargeVariable(string name, long adding, long replacing, string? holder = null, bool adds = false)
    {
        long max = this.Options.MaxStringBytes;
        if (adding > max)
        {
            throw this.TooLarge($"{name}: value", "write the data to a file instead");
        }

        if (adds)
        {
            this.StageAdds(holder ?? name, adding);
        }
        else
        {
            this.StageHolds(holder ?? name, adding);
        }

        if ((this._variableChars += adding) + this.Budget.Parked <= max)
        {
            return;
        }

        this._variableChars = this.StoredChars() - replacing + adding;
        if (this._variableChars + this.Budget.Parked > max) // Waiting pipeline stages hold variables of their own.
        {
            throw this.TooLarge("variables in total", "keep big data in files and unset variables you no longer need");
        }
    }

    // The running flow when it is a pipeline stage, which counts what it holds of its own (see Flow.Written).
    private Flow? Stage => this._running is { ForkedChars: >= 0 } stage ? stage : null;

    /// <summary>
    /// Records that the running stage now holds <paramref name="length"/> characters of its own under <paramref name="key"/>,
    /// in place of what it held there; a value it forked with counts as nothing, since the shell that ran the pipeline keeps it.
    /// </summary>
    internal void StageHolds(string key, long length)
    {
        if (this.Stage is not { } stage)
        {
            return;
        }

        stage.Written += length - (stage.Held.Remove(key, out var old) ? old : 0);
        if (length > 0)
        {
            stage.Held[key] = length;
        }
    }

    // Adds to what the running stage holds under `key` (an element appended, or a forked array it had to copy).
    internal void StageAdds(string key, long length)
    {
        if (this.Stage is { } stage && length > 0)
        {
            stage.Written += length;
            stage.Held[key] = stage.Held.GetValueOrDefault(key) + length;
        }
    }

    // Lets go of what the running stage holds under a name and its elements, when it is unset or replaced as a whole.
    internal void StageDrops(string name)
    {
        if (this.Stage is not { } stage)
        {
            return;
        }

        this.StageHolds(name, 0);
        foreach (var key in stage.Held.Keys.Where(k => k.StartsWith(name + "[", StringComparison.Ordinal)).ToList())
        {
            this.StageHolds(key, 0);
        }
    }

    // For declare -g under a local: the global's entries take the place of the local's for the write (see AtGlobalScopeAsync).
    internal Dictionary<string, long>? StageSwapIn(int depth, string name)
    {
        if (this.Stage is not { } stage)
        {
            return null;
        }

        var visible = stage.Held.Where(e => e.Key == name || e.Key.StartsWith(name + "[", StringComparison.Ordinal)).ToDictionary();
        foreach (var key in visible.Keys)
        {
            stage.Held.Remove(key);
        }

        if (stage.Hidden.Remove((depth, name), out var global) && global > 0)
        {
            stage.Held[name] = global;
        }

        return visible;
    }

    // After the write: what the stage now holds in the global is hidden again, and the local's entries come back.
    internal void StageSwapOut(int depth, string name, Dictionary<string, long>? visible)
    {
        if (this.Stage is not { } stage || visible is null)
        {
            return;
        }

        long global = 0;
        foreach (var key in stage.Held.Keys.Where(k => k == name || k.StartsWith(name + "[", StringComparison.Ordinal)).ToList())
        {
            global += stage.Held[key];
            stage.Held.Remove(key);
        }

        stage.Hidden[(depth, name)] = global;
        foreach (var (key, length) in visible)
        {
            stage.Held[key] = length;
        }
    }

    // A local hides the stage's own value of `name` until the function at `depth` returns; that value is still held.
    internal void StageHides(int depth, string name)
    {
        if (this.Stage is { } stage && !stage.Hidden.ContainsKey((depth, name)))
        {
            stage.Hidden[(depth, name)] = stage.Held.Remove(name, out var own) ? own : 0;
        }
    }

    // The function at `depth` returns: its local of `name` goes, and the value it hid is the stage's again.
    internal void StageReturns(int depth, string name)
    {
        if (this.Stage is not { } stage)
        {
            return;
        }

        this.StageDrops(name);
        if (stage.Hidden.Remove((depth, name), out var own) && own > 0)
        {
            stage.Held[name] = own; // Still in Written, which counted it all along.
        }
    }

    /// <summary>
    /// Counts the characters that variables, aliases and traps hold. They last the whole session, so they share one limit.
    /// </summary>
    private long StoredChars() =>
        this.Environment.Sum(e => (long)e.Key.Length + e.Value.Length)
        + this.Arrays.Values.Sum(a => a.Items.Sum(e => (long)e.Key.Length + e.Value.Length))
        + this.Aliases.Sum(e => (long)e.Key.Length + e.Value.Length)
        + this.Traps.Sum(e => (long)e.Key.Length + e.Value.Length);

    /// <summary>
    /// Adds a line to the history, which keeps the newest lines within the string limit, as HISTSIZE drops the oldest in bash.
    /// </summary>
    private void AddHistory(string line)
    {
        this._history.Add(line);
        this._historyChars += line.Length;
        int drop = 0;
        while (this._historyChars > this.Options.MaxStringBytes && drop < this._history.Count)
        {
            this._historyChars -= this._history[drop++].Length;
        }

        this._history.RemoveRange(0, drop);
    }

    /// <summary>
    /// Gets when the running call must end (<see cref="DateTime.MaxValue"/> between calls); this bounds a mounted source's answers.
    /// </summary>
    internal DateTime CallDeadline => this._callDeadline;

    /// <summary>
    /// Guards recursion over what the agent wrote ([[ ]], test, find, awk, bc). A stack overflow can't be caught in .NET and
    /// would take the host process down, so this ends the call first.
    /// </summary>
    internal static void CheckStack() => CallBudget.CheckStack(static () => new LimitExceeded("maximum nesting level exceeded", "nesting"));

    /// <summary>
    /// Stops the call's time limit while host code waits (an approver), and returns what starts it again with the time that
    /// was left.
    /// </summary>
    internal Action PauseCallBudget()
    {
        if (this._callBudget is not { } budget || this._callDeadline == DateTime.MaxValue)
        {
            return () => { };
        }

        var left = this._callDeadline - DateTime.UtcNow;
        budget.CancelAfter(Timeout.InfiniteTimeSpan);
        return () =>
        {
            this._callDeadline = DateTime.UtcNow + left;
            budget.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.FromTicks(1));
        };
    }

    /// <summary>
    /// Reads the clock the call's deadline is judged by. Production reads <see cref="DateTime.UtcNow"/>; a test sets
    /// <see cref="ShellOptions.DeadlineReadsBeforeTrip"/> to have the deadline pass after that many reads.
    /// </summary>
    private DateTime DeadlineNow() => this.Options.DeadlineReadsBeforeTrip is { } reads ? this.TrippedNow(reads) : DateTime.UtcNow;

    private DateTime TrippedNow(int reads)
    {
        if (this._deadlineReads++ < reads)
        {
            return DateTime.UtcNow;
        }

        this._callBudget?.Cancel(); // The call's token trips with the clock, as the real timer would trip it.
        return this._callDeadline;
    }

    internal void CheckDeadline()
    {
        if (this.DeadlineNow() >= this._callDeadline)
        {
            throw new OperationCanceledException();
        }
    }

    private static string Stopped(string why) =>
        $"[stopped: {why}. Running it again will hit the same limit. Files and variables changed before this point are kept.]";

    internal static string Seconds(TimeSpan t) => $"{t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture)} s";

    /// <summary>
    /// The match timeout for regular expressions: user-supplied patterns can backtrack exponentially, and a match ignores
    /// cancellation.
    /// </summary>
    internal static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Returns <paramref name="re"/>, or a copy whose match timeout is the time the call has left when that is shorter, so one
    /// slow match cannot outlast the call's time limit.
    /// </summary>
    internal Regex Timed(Regex re)
    {
        var left = this._callDeadline - this.DeadlineNow();
        if (left >= re.MatchTimeout)
        {
            return re;
        }

        return new Regex(re.ToString(), re.Options, left > TimeSpan.FromMilliseconds(1) ? left : TimeSpan.FromMilliseconds(1));
    }

    // ---------- re-exports ----------

    // Nothing goes here: C# has no module paths to keep working.
}
