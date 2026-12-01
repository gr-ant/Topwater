// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using Xunit.Abstractions;

namespace Topwater.Tests;

/// <summary>
/// A grammar fuzzer with a resource oracle (decision 074): random scripts built from the shell's syntax (subshells,
/// command substitution, arrays, parameter expansion, brace and extglob expansion, pipelines, functions, loops, here-docs)
/// run under tiny limits in a heap-capped child, and each must finish or stop at a limit within its call budget without
/// growing the heap or crashing the process. Output is never compared: only resources are.
/// </summary>
/// <remarks>
/// Every run uses the same seed and <see cref="DefaultCases"/> scripts. TOPWATER_FUZZ_CASES and TOPWATER_FUZZ_SEED set
/// a longer run (the nightly workflow); a failure prints the seed and the script, so it replays exactly.
/// </remarks>
[Collection(nameof(BudgetProbe))] // one batch of heap-capped children at a time
public class GrammarFuzzTests(ITestOutputHelper output)
{
    private const int DefaultCases = 200;
    private const int DefaultSeed = 74;

    /// <summary>
    /// Builds random scripts from a small bash grammar. Sizes lean towards the big end (10^5 loop bounds, 10^4-deep nesting,
    /// doubling assignments), since the point is to find what nothing charges.
    /// </summary>
    internal sealed class Generator(int seed)
    {
        private static readonly string[] s_commands = ["echo", "printf '%s\\n'", "cat", "tr a b", "sort", "uniq", "wc -c", "head -c 99999", "tail -n 5", "rev", "sed 's/a/aa/g'", "awk '{ print $0 $0 }'", "grep -E '(a|aa)+$'", "cut -c 1-3", "tac", "xargs echo", "jq -R .", "base64", "od -c", "nl", "paste - -", "md5sum", ":", "true"];
        private static readonly string[] s_vars = ["x", "y", "a", "s"];
        private readonly Random _random = new(seed);
        private readonly StringBuilder _hereDocs = new();
        private int _functions;

        private int Pick(int n) => this._random.Next(n);
        private T Pick<T>(T[] items) => items[this._random.Next(items.Length)];
        private bool Chance(int percent) => this._random.Next(100) < percent;
        private string Big() => this.Pick(["3", "100", "5000", "100000", "1000000000"]);

        /// <summary>Gets one script: a few statements on their own lines.</summary>
        public string Script()
        {
            this._functions = 0;
            var lines = Enumerable.Range(0, 1 + this.Pick(4)).Select(_ => this.Statement(4));
            return string.Join("\n", lines);
        }

        private string Statement(int depth)
        {
            if (depth <= 0)
            {
                return this.Simple(0);
            }

            string s = this.Pick(14) switch
            {
                0 => $"( {this.List(depth - 1)} )",
                1 => $"{{ {this.List(depth - 1)}; }}",
                2 => $"for i in {this.Word(depth - 1)} {{1..{this.Big()}}}; do {this.List(depth - 1)}; done",
                3 => $"i=0; while (( i++ < {this.Big()} )); do {this.List(depth - 1)}; done",
                4 => $"if {this.Pipeline(depth - 1)}; then {this.List(depth - 1)}; else {this.List(depth - 1)}; fi",
                5 => this.Function(depth - 1),
                6 => $"{this.Pick(s_vars)}={this.Word(depth - 1)}",
                7 => $"{this.Pick(s_vars)}+={this.Word(depth - 1)}",
                8 => $"{this.Pick(s_vars)}=({this.Words(depth - 1)})",
                9 => $"{this.Pick(s_vars)}+=(\"${{{this.Pick(s_vars)}[@]}}\" \"${{{this.Pick(s_vars)}[@]}}\")", // doubles an array
                10 => this.HereDoc(depth - 1),
                11 => $"case {this.Word(depth - 1)} in @(a|b)*) {this.List(depth - 1)};; *) {this.List(depth - 1)};; esac",
                12 => $"eval {Quote(this.Statement(depth - 1))}",
                _ => this.Pipeline(depth - 1),
            };
            return this.Chance(10) ? s + " &" : s;
        }

        private string List(int depth) => string.Join(this.Pick(["; ", " && ", " || "]), Enumerable.Range(0, 1 + this.Pick(3)).Select(_ => this.Statement(depth)));

        private string Pipeline(int depth) => string.Join(" | ", Enumerable.Range(0, 1 + this.Pick(4)).Select(_ => this.Chance(30) ? this.Statement(depth) : this.Simple(depth)));

        private string Simple(int depth) => this.Pick(s_commands) + " " + this.Words(depth) + this.Redirect();

        private string Redirect() => this.Pick(6) switch
        {
            0 => " > o",
            1 => " >> o",
            2 => " < o",
            3 => " 2>&1",
            _ => "",
        };

        private string Words(int depth) => string.Join(" ", Enumerable.Range(0, this.Pick(4)).Select(_ => this.Word(depth)));

        private string Function(int depth)
        {
            string name = "f" + this._functions++.ToString(CultureInfo.InvariantCulture);
            // calls itself half the time: recursion must end at the stack limit
            string body = this.Chance(50) ? $"{this.List(depth)}; {name} {this.Word(depth)}" : this.List(depth);
            return $"{name}() {{ {body}; }}; {name} {this.Words(depth)}";
        }

        private string HereDoc(int depth)
        {
            string tag = "EOF" + this.Pick(1000).ToString(CultureInfo.InvariantCulture);
            return $"{this.Pick(s_commands)} <<{tag}\n{this.Word(depth)} {this.Word(depth)}\n{tag}";
        }

        private string Word(int depth)
        {
            string v = this.Pick(s_vars);
            if (depth <= 0)
            {
                return this.Pick(["a", "aaaa", "$" + v, "\"$" + v + "\"", "*", "?", "{a,b}", "\"${" + v + "[@]}\""]);
            }

            return this.Pick(20) switch
            {
                0 => $"$({this.Statement(depth - 1)})",
                1 => $"\"$({this.Statement(depth - 1)})\"",
                2 => $"`{this.Simple(0)}`",
                3 => $"$(( {this.Arith(depth - 1)} ))",
                4 => $"${{{v}:-{this.Word(depth - 1)}}}",
                5 => $"${{{v}//a/{this.Word(depth - 1)}}}",
                6 => $"\"${{{v}//?/$" + v + "$" + v + "}\"",                      // squares the length
                7 => $"${{#{v}}}",
                8 => $"${{{v}^^}}${{{v},,}}${{{v}@Q}}",
                9 => $"${{{v}[@]/#/{this.Word(depth - 1)}}}",
                10 => $"{{a,b,c}}{{a,b,c}}{{a,b,c}}{{1..{this.Big()}}}",
                11 => "@(a|b|*(a|aa))+(a)",
                12 => $"$(printf '%0{this.Big()}d' 0)",
                13 => $"\"$(printf '(%.0s' {{1..{this.Big()}}})\"",
                14 => $"<({this.Simple(depth - 1)})",
                15 => $"\"${{{v}:{this.Arith(0)}:{this.Arith(0)}}}\"",
                16 => $"\"${{{v}%%*(a)}}${{{v}##+(a|aa)}}\"",
                17 => $"\"$" + v + "$" + v + "$" + v + "$" + v + "\"",
                18 => $"{this.Word(depth - 1)}{this.Word(depth - 1)}",
                _ => this.Word(0),
            };
        }

        private string Arith(int depth) => depth <= 0
            ? this.Pick(["1", "i", "x", "2**62", "-1", "${#s}"])
            : this.Pick(4) switch
            {
                0 => $"({this.Arith(depth - 1)}) * ({this.Arith(depth - 1)})",
                1 => $"{this.Pick(s_vars)} += {this.Arith(depth - 1)}",
                2 => $"{this.Arith(depth - 1)} ? {this.Arith(depth - 1)} : {this.Arith(depth - 1)}",
                _ => $"{this.Arith(depth - 1)} << {this.Arith(0)}",
            };

        private static string Quote(string s) => "'" + s.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }

    [Fact]
    public void GeneratorIsDeterministic()
    {
        var a = new Generator(DefaultSeed);
        var b = new Generator(DefaultSeed);
        for (int i = 0; i < 50; i++)
        {
            Assert.Equal(a.Script(), b.Script());
        }
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void RandomScriptsStayInTheirBudget()
    {
        int count = int.TryParse(Environment.GetEnvironmentVariable("TOPWATER_FUZZ_CASES"), out var n) ? n : DefaultCases;
        int seed = int.TryParse(Environment.GetEnvironmentVariable("TOPWATER_FUZZ_SEED"), out var s) ? s : DefaultSeed;
        var generator = new Generator(seed);
        var cases = Enumerable.Range(0, count).Select(i => new ProbeCase($"fuzz-{seed}-{i}", "shopt -s extglob\n" + generator.Script(), 1)).ToList();
        var watch = Stopwatch.StartNew();
        var results = BudgetProbe.RunInChildren(cases, BudgetInvariantTests.Workers());
        output.WriteLine($"{count} scripts (seed {seed}) in {watch.Elapsed.TotalSeconds:F0} s; {results.Count(r => r.Exit == 0)} exited 0");
        foreach (var r in results.OrderByDescending(r => r.PeakMb).Take(5))
        {
            output.WriteLine($"  {r.PeakMb,4} MB {r.Ms,6} ms  {r.Id}");
        }

        var failed = results.Where(r => r.Failure != null).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        Assert.True(failed.Count == 0, $"seed {seed}: generated scripts broke the budget:\n" + string.Join("\n", failed.Select(r =>
            $"{r.Id}: {r.Failure}\n{cases.First(c => c.Id == r.Id).Script}\n---")));
    }
}
