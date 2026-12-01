// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Management.Automation.Language;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using VariablePath = System.Management.Automation.VariablePath;

namespace Topwater.PowerShell;

internal sealed partial class Evaluator
{
    // ---------- the check before a run ----------

    private static readonly HashSet<Type> s_allowedNodes =
    [
        typeof(ScriptBlockAst), typeof(ParamBlockAst), typeof(ParameterAst), typeof(NamedBlockAst), typeof(StatementBlockAst),
        typeof(PipelineAst), typeof(PipelineChainAst), typeof(CommandAst), typeof(CommandExpressionAst), typeof(CommandParameterAst),
        typeof(AssignmentStatementAst), typeof(IfStatementAst), typeof(ForEachStatementAst), typeof(ForStatementAst),
        typeof(WhileStatementAst), typeof(DoWhileStatementAst), typeof(DoUntilStatementAst), typeof(FunctionDefinitionAst),
        typeof(ReturnStatementAst), typeof(ExitStatementAst), typeof(ThrowStatementAst), typeof(BreakStatementAst),
        typeof(ContinueStatementAst), typeof(TryStatementAst), typeof(CatchClauseAst), typeof(FileRedirectionAst),
        typeof(MergingRedirectionAst), typeof(BinaryExpressionAst), typeof(UnaryExpressionAst), typeof(ConvertExpressionAst),
        typeof(TypeConstraintAst), typeof(AttributeAst), typeof(NamedAttributeArgumentAst), typeof(TypeExpressionAst),
        typeof(ConstantExpressionAst), typeof(StringConstantExpressionAst), typeof(ExpandableStringExpressionAst),
        typeof(VariableExpressionAst), typeof(ArrayLiteralAst), typeof(ArrayExpressionAst), typeof(SubExpressionAst),
        typeof(ParenExpressionAst), typeof(HashtableAst), typeof(ScriptBlockExpressionAst), typeof(MemberExpressionAst),
        typeof(InvokeMemberExpressionAst), typeof(IndexExpressionAst), typeof(TernaryExpressionAst),
    ];

    /// <summary>
    /// The type names a script may write: casts, parameter types, <c>-is</c> and <c>-as</c>. Nothing else of .NET exists.
    /// </summary>
    private static readonly HashSet<string> s_types = new(StringComparer.OrdinalIgnoreCase)
    {
        "int", "int32", "long", "int64", "double", "decimal", "string", "bool", "boolean", "char", "array", "object[]",
        "string[]", "int[]", "hashtable", "ordered", "pscustomobject", "psobject", "object", "switch", "void",
        "parameter", "cmdletbinding", "alias", "validateset", "validatenotnullorempty", "math",
    };

    /// <summary>
    /// Returns why a script can't run, or <see langword="null"/> when every part of it is implemented.
    /// </summary>
    internal static string? Check(ScriptBlockAst ast)
    {
        if (ast.UsingStatements.Count > 0 || ast.ScriptRequirements?.RequiredModules.Count > 0)
        {
            return "'using' and '#requires -Modules' are not supported: modules can't be loaded.";
        }

        foreach (var node in ast.FindAll(_ => true, searchNestedScriptBlocks: true))
        {
            if (!s_allowedNodes.Contains(node.GetType()))
            {
                return $"{Describe(node)} is not supported (line {node.Extent.StartLineNumber}).";
            }

            string? type = node switch
            {
                TypeConstraintAst t => t.TypeName.FullName,
                TypeExpressionAst t => t.TypeName.FullName,
                AttributeAst a => a.TypeName.FullName,
                _ => null,
            };
            if (type != null && !s_types.Contains(TypeKey(type)))
            {
                return $"the type [{type}] is not available (line {node.Extent.StartLineNumber}); only basic types are.";
            }

            if (node is ParameterAst { Attributes.Count: > 0 } p && p.Attributes.OfType<TypeConstraintAst>().Count() > 1)
            {
                return $"a parameter may have one type (line {node.Extent.StartLineNumber}).";
            }

            if (node is FunctionDefinitionAst { Body.DynamicParamBlock: not null } or ScriptBlockAst { DynamicParamBlock: not null })
            {
                return "dynamicparam is not supported.";
            }
        }

        return null;
    }

    private static string TypeKey(string name)
    {
        name = name.Trim();
        if (name.StartsWith("System.", StringComparison.OrdinalIgnoreCase))
        {
            name = name[7..];
        }

        return name switch
        {
            _ when name.Equals("Management.Automation.PSCustomObject", StringComparison.OrdinalIgnoreCase) => "pscustomobject",
            _ when name.Equals("Collections.Hashtable", StringComparison.OrdinalIgnoreCase) => "hashtable",
            _ when name.Equals("Object", StringComparison.OrdinalIgnoreCase) => "object",
            _ => name,
        };
    }

    private static string Describe(Ast node) => node switch
    {
        TypeDefinitionAst => "'class' and 'enum'",
        SwitchStatementAst => "'switch'",
        TrapStatementAst => "'trap'",
        DataStatementAst => "'data'",
        UsingExpressionAst => "'$using:'",
        _ => node.GetType().Name.Replace("Ast", "", StringComparison.Ordinal),
    };

    // ---------- expressions ----------

    /// <summary>
    /// Gets the value of a statement used as a value: a pipeline's output, unwrapped as assignment does (nothing gives
    /// <see langword="null"/>, one item gives the item, more give an array), or the value of a lone expression.
    /// </summary>
    private async Task<object?> ValueOfAsync(StatementAst s)
    {
        if (s is PipelineAst { PipelineElements: [CommandExpressionAst { Redirections.Count: 0 } only] })
        {
            return await this.EvalAsync(only.Expression).ConfigureAwait(false);
        }

        if (s is CommandExpressionAst { Redirections.Count: 0 } bare)
        {
            return await this.EvalAsync(bare.Expression).ConfigureAwait(false);
        }

        var output = new List<object?>();
        await this.ExecAsync(s, output).ConfigureAwait(false);
        return Unwrap(output);
    }

    private static object? Unwrap(List<object?> output) => output.Count switch
    {
        0 => null,
        1 => output[0],
        _ => output.ToArray(),
    };

    internal async Task<object?> EvalAsync(ExpressionAst e)
    {
        this.Tick();
        switch (e)
        {
            case StringConstantExpressionAst s:
                return s.Value;
            case ConstantExpressionAst c:
                return c.Value is decimal d ? (double)d : c.Value;
            case ExpandableStringExpressionAst x:
                return await this.ExpandAsync(x).ConfigureAwait(false);
            case VariableExpressionAst v:
                return this.GetVariable(v.VariablePath);
            case ArrayLiteralAst a:
            {
                var items = new object?[a.Elements.Count];
                for (int i = 0; i < items.Length; i++)
                {
                    items[i] = await this.EvalAsync(a.Elements[i]).ConfigureAwait(false);
                }

                this.Charge(8L * items.Length);
                return items;
            }

            case ArrayExpressionAst a:
            {
                var output = new List<object?>();
                await this.RunStatementsAsync(a.SubExpression.Statements, output).ConfigureAwait(false);
                return output.ToArray();
            }

            case SubExpressionAst s:
            {
                var output = new List<object?>();
                await this.RunStatementsAsync(s.SubExpression.Statements, output).ConfigureAwait(false);
                return Unwrap(output);
            }

            case ParenExpressionAst p:
                return await this.ValueOfAsync(p.Pipeline).ConfigureAwait(false);
            case HashtableAst h:
            {
                var table = new PsObject(true);
                foreach (var (key, value) in h.KeyValuePairs)
                {
                    var k = this.ToStr(await this.EvalAsync(key).ConfigureAwait(false));
                    if (table.Has(k))
                    {
                        throw new PsError("ParserError", $"Duplicate keys '{k}' are not allowed in hash literals.");
                    }

                    var v = await this.ValueOfAsync(value).ConfigureAwait(false);
                    this.Charge(64);
                    this.Retain(k);
                    this.Retain(v);
                    table.Set(k, v);
                }

                return table;
            }

            case ScriptBlockExpressionAst sb:
                return new ScriptBlockValue(sb.ScriptBlock);
            case TernaryExpressionAst t:
                return ToBool(await this.EvalAsync(t.Condition).ConfigureAwait(false))
                    ? await this.EvalAsync(t.IfTrue).ConfigureAwait(false)
                    : await this.EvalAsync(t.IfFalse).ConfigureAwait(false);
            case ConvertExpressionAst c:
                return this.Convert(await this.EvalAsync(c.Child).ConfigureAwait(false), c.Type.TypeName.FullName);
            case TypeExpressionAst t:
                throw new PsError("NotSupported", $"[{t.TypeName.FullName}] can only be used for its static members.");
            case BinaryExpressionAst b:
                return await this.BinaryAsync(b).ConfigureAwait(false);
            case UnaryExpressionAst u:
                return await this.UnaryAsync(u).ConfigureAwait(false);
            case InvokeMemberExpressionAst m:
            {
                var args = new List<object?>();
                foreach (var a in (IEnumerable<ExpressionAst>?)m.Arguments ?? [])
                {
                    args.Add(await this.EvalAsync(a).ConfigureAwait(false));
                }

                string method = await this.MemberNameAsync(m.Member).ConfigureAwait(false);
                if (m.Static)
                {
                    return this.CallStatic(((TypeExpressionAst)m.Expression).TypeName.FullName, method, args);
                }

                var target = await this.EvalAsync(m.Expression).ConfigureAwait(false);
                if (m.NullConditional && target == null)
                {
                    return null;
                }

                return this.CallMethod(target, method, args);
            }

            case MemberExpressionAst m:
            {
                string name = await this.MemberNameAsync(m.Member).ConfigureAwait(false);
                if (m.Static)
                {
                    return this.CallStatic(((TypeExpressionAst)m.Expression).TypeName.FullName, name, null);
                }

                var target = await this.EvalAsync(m.Expression).ConfigureAwait(false);
                return m.NullConditional && target == null ? null : this.GetMember(target, name);
            }

            case IndexExpressionAst ix:
            {
                var target = await this.EvalAsync(ix.Target).ConfigureAwait(false);
                if (ix.NullConditional && target == null)
                {
                    return null;
                }

                return this.Index(target, await this.EvalAsync(ix.Index).ConfigureAwait(false));
            }

            default:
                throw new PsError("NotSupported", $"{Describe(e)} is not supported.") { Terminating = true };
        }
    }

    private async Task<string> MemberNameAsync(CommandElementAst member) => member is StringConstantExpressionAst s
        ? s.Value
        : this.ToStr(await this.EvalAsync((ExpressionAst)member).ConfigureAwait(false));

    /// <summary>
    /// Expands a double-quoted string: its <c>$name</c> and <c>$(...)</c> parts, and its backtick escapes.
    /// </summary>
    private async Task<string> ExpandAsync(ExpandableStringExpressionAst x)
    {
        string raw = x.Extent.Text;
        int start, end;
        if (x.StringConstantType == StringConstantType.DoubleQuotedHereString)
        {
            start = raw.IndexOf('\n') + 1;
            end = raw.LastIndexOf('\n');
            if (end > 0 && raw[end - 1] == '\r')
            {
                end--;
            }

            end = Math.Max(start, end);
        }
        else if (x.StringConstantType == StringConstantType.DoubleQuoted)
        {
            (start, end) = (1, raw.Length - 1);
        }
        else
        {
            (start, end) = (0, raw.Length); // A bare word with a variable in it, as a command argument.
        }

        var nested = x.NestedExpressions.OrderBy(n => n.Extent.StartOffset).ToList();
        var sb = new StringBuilder();
        int next = 0;
        for (int i = start; i < end; i++)
        {
            int at = i + x.Extent.StartOffset;
            if (next < nested.Count && nested[next].Extent.StartOffset == at)
            {
                var value = await this.EvalAsync(nested[next]).ConfigureAwait(false);
                sb.Append(this.ToStr(value));
                this.CheckLength(sb.Length);
                i += nested[next].Extent.EndOffset - nested[next].Extent.StartOffset - 1;
                next++;
                continue;
            }

            char ch = raw[i];
            if (ch == '`' && i + 1 < end)
            {
                char esc = raw[++i];
                sb.Append(esc switch
                {
                    'n' => "\n",
                    't' => "\t",
                    'r' => "\r",
                    '0' => "\0",
                    'a' => "\a",
                    'b' => "\b",
                    'f' => "\f",
                    'v' => "\v",
                    'e' => "\u001b",
                    _ => esc.ToString(),
                });
                continue;
            }

            if (ch == '"' && x.StringConstantType == StringConstantType.DoubleQuoted && i + 1 < end && raw[i + 1] == '"')
            {
                i++;
            }

            sb.Append(ch);
        }

        return this.Str(sb.ToString());
    }

    // ---------- variables ----------

    private object? GetVariable(VariablePath path)
    {
        string name = path.UserPath;
        if (path.IsDriveQualified)
        {
            if (path.DriveName.Equals("env", StringComparison.OrdinalIgnoreCase))
            {
                return this._env.TryGetValue(name[(name.IndexOf(':') + 1)..], out var v) ? v : null;
            }

            if (path.DriveName.Equals("variable", StringComparison.OrdinalIgnoreCase))
            {
                name = name[(name.IndexOf(':') + 1)..];
            }
            else
            {
                throw new PsError("NotSupported", $"The drive '{path.DriveName}:' is not available.");
            }
        }

        int colon = name.IndexOf(':');
        if (colon > 0)
        {
            name = name[(colon + 1)..]; // $script:x, $global:x, $local:x
        }

        switch (name.ToLowerInvariant())
        {
            case "true":
                return true;
            case "false":
                return false;
            case "null":
                return null;
            case "pwd":
                return this._location;
            case "psitem":
                name = "_";
                break;
            default:
                break;
        }

        if (!this._scope.TryGet(name, out var value))
        {
            return null;
        }

        if (value is PsList grown)
        {
            // The array leaves the variable: from now on it is a plain array, and the next += copies it.
            value = grown.ToArray();
            for (var s = this._scope; s != null; s = s.Parent)
            {
                if (s.Variables.ContainsKey(name))
                {
                    s.Variables[name] = value;
                    break;
                }
            }
        }

        return value;
    }

    private void SetVariable(VariablePath path, object? value)
    {
        string name = path.UserPath;
        if (path.IsDriveQualified && path.DriveName.Equals("env", StringComparison.OrdinalIgnoreCase))
        {
            var key = name[(name.IndexOf(':') + 1)..];
            if (value == null)
            {
                this._env.Remove(key);
            }
            else
            {
                this._env[key] = this.ToStr(value);
            }

            return;
        }

        if (path.IsDriveQualified && !path.DriveName.Equals("variable", StringComparison.OrdinalIgnoreCase))
        {
            throw new PsError("NotSupported", $"The drive '{path.DriveName}:' is not available.");
        }

        var target = path.IsGlobal || path.IsScript ? this._global : this._scope;
        int colon = name.IndexOf(':');
        name = colon > 0 ? name[(colon + 1)..] : name;
        if (name is "true" or "false" or "null" || name.Equals("true", StringComparison.OrdinalIgnoreCase) || name.Equals("false", StringComparison.OrdinalIgnoreCase) || name.Equals("null", StringComparison.OrdinalIgnoreCase))
        {
            if (name.Equals("null", StringComparison.OrdinalIgnoreCase))
            {
                return; // $null = ... discards.
            }

            throw new PsError("SessionStateUnauthorizedAccessException", $"Cannot overwrite variable {name} because it is read-only or constant.");
        }

        this.Charge(16);
        this.Retain(value);
        target.Variables[name] = value;
    }

    private async Task AssignAsync(AssignmentStatementAst a)
    {
        var left = a.Left;
        var right = await this.ValueOfAsync(a.Right).ConfigureAwait(false);
        if (left is ConvertExpressionAst cast)
        {
            right = this.Convert(right, cast.Type.TypeName.FullName);
            left = cast.Child;
        }

        if (a.Operator == TokenKind.PlusEquals && left is VariableExpressionAst v && !v.VariablePath.IsDriveQualified
            && this.GetRawVariable(v.VariablePath, out bool local) is IList<object?> list)
        {
            // $a += x grows the array in place while only this variable holds it, so a loop that builds a result is
            // linear. Any other read of the variable turns it back into a plain array (GetVariable).
            if (list is not PsList grown || !local)
            {
                this.Charge(8L * list.Count);
                grown = new PsList(list);
            }

            foreach (var item in this.Enumerate(right))
            {
                this.Charge(16);
                this.Retain(item);
                grown.Add(item);
            }

            this.SetVariable(v.VariablePath, grown);
            return;
        }

        if (a.Operator != TokenKind.Equals)
        {
            var current = await this.EvalAsync(left).ConfigureAwait(false);
            right = a.Operator switch
            {
                TokenKind.PlusEquals => this.Add(current, right),
                TokenKind.MinusEquals => this.Arith(current, right, TokenKind.Minus),
                TokenKind.MultiplyEquals => this.Multiply(current, right),
                TokenKind.DivideEquals => this.Arith(current, right, TokenKind.Divide),
                TokenKind.RemainderEquals => this.Arith(current, right, TokenKind.Rem),
                _ => throw new PsError("NotSupported", $"The operator {a.Operator} is not supported."),
            };
        }

        await this.StoreAsync(left, right).ConfigureAwait(false);
    }

    private object? GetRawVariable(VariablePath path, out bool local)
    {
        string name = path.UserPath[(path.UserPath.IndexOf(':') + 1)..];
        var scope = path.IsGlobal || path.IsScript ? this._global : this._scope;
        local = scope.Variables.ContainsKey(name);
        return local ? scope.Variables[name] : this._scope.TryGet(name, out var v) ? v : null;
    }

    private async Task StoreAsync(ExpressionAst left, object? value)
    {
        switch (left)
        {
            case VariableExpressionAst v:
                this.SetVariable(v.VariablePath, value);
                break;
            case ArrayLiteralAst many:
            {
                var items = this.Enumerate(value).ToList();
                for (int i = 0; i < many.Elements.Count; i++)
                {
                    object? part = i == many.Elements.Count - 1 && items.Count > many.Elements.Count
                        ? items.Skip(i).ToArray()
                        : i < items.Count ? items[i] : null;
                    await this.StoreAsync(many.Elements[i], part).ConfigureAwait(false);
                }

                break;
            }

            case MemberExpressionAst m when !m.Static:
            {
                var target = await this.EvalAsync(m.Expression).ConfigureAwait(false);
                string name = await this.MemberNameAsync(m.Member).ConfigureAwait(false);
                if (target is not PsObject obj || (!obj.IsHashtable && !obj.Has(name)))
                {
                    throw new PsError("SetValueInvocationException", $"The property '{name}' cannot be found on this object. Verify that the property exists and can be set.");
                }

                this.Charge(32);
                this.Retain(name);
                this.Retain(value);
                obj.Set(name, value);
                break;
            }

            case IndexExpressionAst ix:
            {
                var target = await this.EvalAsync(ix.Target).ConfigureAwait(false);
                var index = await this.EvalAsync(ix.Index).ConfigureAwait(false);
                if (target is PsObject { IsHashtable: true } table)
                {
                    string key = this.Str(this.ToStr(index));
                    this.Charge(64);
                    this.Retain(key);
                    this.Retain(value);
                    table.Set(key, value);
                }
                else if (target is IList<object?> list)
                {
                    long i = ToLong(index);
                    i = i < 0 ? list.Count + i : i;
                    if (i < 0 || i >= list.Count)
                    {
                        throw new PsError("IndexOutOfRangeException", "Index was outside the bounds of the array.");
                    }

                    this.Retain(value);
                    list[(int)i] = value;
                }
                else
                {
                    throw new PsError("NotSupported", "Unable to index into this value.");
                }

                break;
            }

            default:
                throw new PsError("NotSupported", "The assignment expression is not valid.");
        }
    }

    // ---------- operators ----------

    private async Task<object?> BinaryAsync(BinaryExpressionAst b)
    {
        // -and and -or don't evaluate their right side when the left decides.
        if (b.Operator == TokenKind.And)
        {
            return ToBool(await this.EvalAsync(b.Left).ConfigureAwait(false)) && ToBool(await this.EvalAsync(b.Right).ConfigureAwait(false));
        }

        if (b.Operator == TokenKind.Or)
        {
            return ToBool(await this.EvalAsync(b.Left).ConfigureAwait(false)) || ToBool(await this.EvalAsync(b.Right).ConfigureAwait(false));
        }

        if (b.Operator == TokenKind.QuestionQuestion)
        {
            return await this.EvalAsync(b.Left).ConfigureAwait(false) ?? await this.EvalAsync(b.Right).ConfigureAwait(false);
        }

        var left = await this.EvalAsync(b.Left).ConfigureAwait(false);
        var right = b.Operator is TokenKind.Is or TokenKind.IsNot or TokenKind.As && b.Right is TypeExpressionAst type
            ? type.TypeName.FullName
            : await this.EvalAsync(b.Right).ConfigureAwait(false);
        return this.Binary(b.Operator, left, right);
    }

    internal object? Binary(TokenKind op, object? left, object? right)
    {
        switch (op)
        {
            case TokenKind.Plus:
                return this.Add(left, right);
            case TokenKind.Multiply:
                return this.Multiply(left, right);
            case TokenKind.Minus:
            case TokenKind.Divide:
            case TokenKind.Rem:
                return this.Arith(left, right, op);
            case TokenKind.Band:
            case TokenKind.Bor:
            case TokenKind.Bxor:
            case TokenKind.Shl:
            case TokenKind.Shr:
                return Bitwise(op, ToLong(left), ToLong(right));
            case TokenKind.Xor:
                return ToBool(left) ^ ToBool(right);
            case TokenKind.DotDot:
                return this.Range(left, right);
            case TokenKind.Format:
                return this.FormatOperator(this.ToStr(left), right);
            case TokenKind.Join:
                return this.Join(left, this.ToStr(right));
            case TokenKind.Isplit:
            case TokenKind.Csplit:
                return this.Split(left, right, op == TokenKind.Csplit);
            case TokenKind.Ireplace:
            case TokenKind.Creplace:
                return this.Replace(left, right, op == TokenKind.Creplace);
            case TokenKind.Icontains:
            case TokenKind.Ccontains:
                return this.Enumerate(left).Any(x => this.PsEquals(x, right, op == TokenKind.Ccontains));
            case TokenKind.Inotcontains:
            case TokenKind.Cnotcontains:
                return !this.Enumerate(left).Any(x => this.PsEquals(x, right, op == TokenKind.Cnotcontains));
            case TokenKind.Iin:
            case TokenKind.Cin:
                return this.Enumerate(right).Any(x => this.PsEquals(x, left, op == TokenKind.Cin));
            case TokenKind.Inotin:
            case TokenKind.Cnotin:
                return !this.Enumerate(right).Any(x => this.PsEquals(x, left, op == TokenKind.Cnotin));
            case TokenKind.Is:
                return this.IsType(left, this.TypeOperand(right));
            case TokenKind.IsNot:
                return !this.IsType(left, this.TypeOperand(right));
            case TokenKind.As:
                try
                {
                    return this.Convert(left, this.TypeOperand(right));
                }
                catch (PsError e) when (!e.Message.Contains("is not available", StringComparison.Ordinal))
                {
                    return null;
                }

            default:
                break;
        }

        if (Comparison(op) is { } cmp)
        {
            if (left is IList<object?> list)
            {
                // A comparison with an array on the left filters it.
                var kept = this.Enumerate(list).Where(x => this.Compare(cmp.Name, x, right, cmp.CaseSensitive)).ToArray();
                this.Charge(8L * kept.Length);
                return kept;
            }

            return this.Compare(cmp.Name, left, right, cmp.CaseSensitive);
        }

        throw new PsError("NotSupported", $"The operator {op} is not supported.");
    }

    private static object Bitwise(TokenKind op, long x, long y)
    {
        long r = op switch
        {
            TokenKind.Band => x & y,
            TokenKind.Bor => x | y,
            TokenKind.Bxor => x ^ y,
            TokenKind.Shl => x << (int)(y & 63),
            _ => x >> (int)(y & 63),
        };
        return r is >= int.MinValue and <= int.MaxValue ? (int)r : r;
    }

    private static (string Name, bool CaseSensitive)? Comparison(TokenKind op) => op switch
    {
        TokenKind.Ieq => ("eq", false),
        TokenKind.Ceq => ("eq", true),
        TokenKind.Ine => ("ne", false),
        TokenKind.Cne => ("ne", true),
        TokenKind.Igt => ("gt", false),
        TokenKind.Cgt => ("gt", true),
        TokenKind.Ige => ("ge", false),
        TokenKind.Cge => ("ge", true),
        TokenKind.Ilt => ("lt", false),
        TokenKind.Clt => ("lt", true),
        TokenKind.Ile => ("le", false),
        TokenKind.Cle => ("le", true),
        TokenKind.Ilike => ("like", false),
        TokenKind.Clike => ("like", true),
        TokenKind.Inotlike => ("notlike", false),
        TokenKind.Cnotlike => ("notlike", true),
        TokenKind.Imatch => ("match", false),
        TokenKind.Cmatch => ("match", true),
        TokenKind.Inotmatch => ("notmatch", false),
        TokenKind.Cnotmatch => ("notmatch", true),
        _ => null,
    };

    internal bool Compare(string op, object? left, object? right, bool caseSensitive = false)
    {
        switch (op)
        {
            case "eq":
                return this.PsEquals(left, right, caseSensitive);
            case "ne":
                return !this.PsEquals(left, right, caseSensitive);
            case "gt":
                return this.Order(left, right, caseSensitive) > 0;
            case "ge":
                return this.Order(left, right, caseSensitive) >= 0;
            case "lt":
                return this.Order(left, right, caseSensitive) < 0;
            case "le":
                return this.Order(left, right, caseSensitive) <= 0;
            case "like":
                return this.Wildcard(this.ToStr(right), caseSensitive).IsMatch(this.ToStr(left));
            case "notlike":
                return !this.Wildcard(this.ToStr(right), caseSensitive).IsMatch(this.ToStr(left));
            case "match":
            case "notmatch":
            {
                var m = this.Pattern(this.ToStr(right), caseSensitive).Match(this.ToStr(left));
                if (m.Success && op == "match")
                {
                    var matches = new PsObject(true);
                    var re = this.Pattern(this.ToStr(right), caseSensitive);
                    var names = re.GetGroupNames();

                    // A capture is only positions until its text is asked for: the groups' total length is charged first,
                    // so many overlapping groups (each a copy of most of the input) stop before they are copied.
                    long total = 0;
                    foreach (var name in names)
                    {
                        this.WalkStep();
                        total += m.Groups[name].Success ? m.Groups[name].Length : 0;
                    }

                    this.Charge(Evaluator.SafeMultiply(2, total) + (64L * names.Length));
                    foreach (var name in names)
                    {
                        if (m.Groups[name].Success)
                        {
                            matches.Set(name, this.Charged(m.Groups[name].Value));
                        }
                    }

                    this.Retain(matches);
                    this._scope.Variables["matches"] = matches;
                }

                return m.Success == (op == "match");
            }

            default:
                throw new PsError("NotSupported", $"-{op} is not supported.");
        }
    }

    internal bool PsEquals(object? a, object? b, bool caseSensitive = false)
    {
        if (a == null || b == null)
        {
            return a == null && b == null;
        }

        if (IsNumber(a))
        {
            return TryNumber(b, out var nb) && TryNumber(a, out var na) && (na is double || nb is double ? ToDouble(na) == ToDouble(nb) : System.Convert.ToInt64(na) == System.Convert.ToInt64(nb));
        }

        if (a is bool ba)
        {
            return ba == ToBool(b);
        }

        if (a is string or char)
        {
            return string.Equals(this.ToStr(a), this.ToStr(b), caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
        }

        if (a is DateTime da && b is DateTime db)
        {
            return da == db;
        }

        return ReferenceEquals(a, b) || Equals(a, b);
    }

    /// <summary>
    /// Orders two values as PowerShell compares them: by the left value's kind, numbers as numbers, text without case.
    /// </summary>
    internal int Order(object? a, object? b, bool caseSensitive = false)
    {
        if (a == null || b == null)
        {
            return a == null ? (b == null ? 0 : -1) : 1;
        }

        if (IsNumber(a) && TryNumber(b, out var nb))
        {
            return ToDouble(a).CompareTo(ToDouble(nb));
        }

        if (a is DateTime da && b is DateTime db)
        {
            return da.CompareTo(db);
        }

        if (a is bool ba)
        {
            return ba.CompareTo(ToBool(b));
        }

        return string.Compare(this.ToStr(a), this.ToStr(b), CultureInfo.InvariantCulture, caseSensitive ? CompareOptions.None : CompareOptions.IgnoreCase);
    }

    private object? Add(object? a, object? b)
    {
        switch (a)
        {
            case null:
                return b;
            case string s:
            {
                var t = this.ToStr(b);
                this.CheckLength((long)s.Length + t.Length);
                return this.Str(s + t);
            }

            case char c:
                return this.Add(c.ToString(), b);
            case IList<object?> list:
            {
                var more = b is IList<object?> l2 ? l2 : [b];
                this.Charge(8L * (list.Count + more.Count));
                return list.Concat(more).ToArray();
            }

            case PsObject { IsHashtable: true } h when b is PsObject { IsHashtable: true } h2:
            {
                var merged = h.Clone(true);
                foreach (var (k, v) in h2.Pairs)
                {
                    if (merged.Has(k))
                    {
                        throw new PsError("ArgumentException", $"Item has already been added. Key in dictionary: '{k}'  Key being added: '{k}'");
                    }

                    this.Charge(64);
                    merged.Set(k, v);
                }

                return merged;
            }

            default:
                return this.Arith(a, b, TokenKind.Plus);
        }
    }

    private object? Multiply(object? a, object? b)
    {
        // As in PowerShell, the repeat count of a string or array must be an Int32.
        long Count()
        {
            long n = ToLong(b);
            return n <= int.MaxValue ? n : throw new PsError("RuntimeException", $"Cannot convert value \"{this.ToStr(b)}\" to type \"System.Int32\".");
        }

        if (a is string s)
        {
            long n = ToLong(b);
            if (n <= 0 || s.Length == 0)
            {
                return "";
            }

            // The size limit first: a count that overflows the length is a string far past it, which ends the call.
            long length = SafeMultiply(s.Length, n);
            this.CheckLength(length > int.MaxValue ? long.MaxValue : length);
            n = Count();
            this.Charge(SafeMultiply(2, length));
            return this.Charged(new StringBuilder((int)length).Insert(0, s, (int)n).ToString());
        }

        if (a is IList<object?> list)
        {
            long n = Count();
            if (n <= 0 || list.Count == 0)
            {
                return Array.Empty<object?>();
            }

            long count = SafeMultiply(list.Count, n);
            if (count > Array.MaxLength)
            {
                throw Shell.TooLarge("pwsh: array", Array.MaxLength, "build smaller arrays");
            }

            this.Charge(SafeMultiply(8, count));
            var result = new List<object?>((int)count);
            for (long i = 0; i < n; i++)
            {
                this._ct.ThrowIfCancellationRequested();
                result.AddRange(list);
            }

            return result.ToArray();
        }

        return this.Arith(a, b, TokenKind.Multiply);
    }

    private object Arith(object? a, object? b, TokenKind op)
    {
        if (!TryNumber(a ?? 0, out var x) || !TryNumber(b ?? 0, out var y))
        {
            var bad = TryNumber(a ?? 0, out _) ? b : a;
            throw new PsError("RuntimeException", $"Cannot convert value \"{this.ToStr(bad)}\" to a number.");
        }

        if (x is double || y is double)
        {
            double dx = ToDouble(x), dy = ToDouble(y);
            return op switch
            {
                TokenKind.Plus => dx + dy,
                TokenKind.Minus => dx - dy,
                TokenKind.Multiply => dx * dy,
                TokenKind.Divide => dy == 0 ? throw new PsError("RuntimeException", "Attempted to divide by zero.") : dx / dy,
                _ => dx % dy,
            };
        }

        long lx = System.Convert.ToInt64(x), ly = System.Convert.ToInt64(y);
        try
        {
            long r = op switch
            {
                TokenKind.Plus => checked(lx + ly),
                TokenKind.Minus => checked(lx - ly),
                TokenKind.Multiply => checked(lx * ly),
                TokenKind.Divide when ly == 0 => throw new PsError("RuntimeException", "Attempted to divide by zero."),
                TokenKind.Divide when lx % ly != 0 => throw new ArithmeticException(),
                TokenKind.Divide => lx / ly,
                _ when ly == 0 => throw new PsError("RuntimeException", "Attempted to divide by zero."),
                _ => lx % ly,
            };
            return r is >= int.MinValue and <= int.MaxValue ? (int)r : r;
        }
        catch (ArithmeticException)
        {
            return this.Arith((double)lx, (double)ly, op);
        }
    }

    private object?[] Range(object? from, object? to)
    {
        long a = ToLong(from), b = ToLong(to);
        long count;
        try
        {
            count = checked(Math.Abs(checked(b - a)) + 1);
        }
        catch (OverflowException)
        {
            count = long.MaxValue;
        }

        if (count > Array.MaxLength)
        {
            throw Shell.TooLarge("pwsh: range", Array.MaxLength, "use a smaller range or a loop");
        }

        this.Charge(SafeMultiply(16, count));
        var items = new object?[count];
        for (long i = 0; i < count; i++)
        {
            long v = a <= b ? a + i : a - i;
            items[i] = v is >= int.MinValue and <= int.MaxValue ? (int)v : v;
        }

        return items;
    }

    private static readonly Regex s_replacementRefs = new(@"\$(\d+|\{[^}]*\}|[&_`'+$])", RegexOptions.CultureInvariant);
    private static readonly Regex s_formatParts = new(@"\G\{\s*(\d{1,5})\s*(?:,\s*(-?\d{1,5})\s*)?(?::([^{}]*))?\}", RegexOptions.CultureInvariant);

    private string FormatOperator(string format, object? args)
    {
        var values = this.Enumerate(args).Select(v => v is PsObject or IList<object?> or ScriptBlockValue ? this.Str(this.ToStr(v)) : v).ToArray();

        // Each item is formatted on its own and appended to a builder that checks the length as it grows, so neither a
        // wide alignment nor a long number format ({0:N} of 1e308) can grow the result past the limit inside one call.
        var sb = new StringBuilder();
        var oneItem = new Dictionary<string, CompositeFormat>(StringComparer.Ordinal);
        for (int i = 0; i < format.Length; i++)
        {
            char c = format[i];
            if ((c == '{' || c == '}') && i + 1 < format.Length && format[i + 1] == c)
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (c == '}')
            {
                throw new PsError("FormatException", "Input string was not in a correct format.");
            }

            if (c != '{')
            {
                sb.Append(c);
                continue;
            }

            int close = format.IndexOf('}', i);
            if (close > 0 && Regex.IsMatch(format.AsSpan(i, close - i + 1), @"\d{6,}"))
            {
                throw new PsError("FormatException", "A number in a format item is too large.");
            }

            var item = close < 0 ? Match.Empty : s_formatParts.Match(format, i, close - i + 1);
            if (!item.Success)
            {
                throw new PsError("FormatException", "Input string was not in a correct format.");
            }

            int index = int.Parse(item.Groups[1].Value, CultureInfo.InvariantCulture);
            if (index >= values.Length)
            {
                throw new PsError("FormatException", "Index (zero based) must be greater than or equal to zero and less than the size of the argument list.");
            }

            // Formatted straight into the builder; the one-item format is parsed once per distinct item.
            string spec = (item.Groups[2].Success ? "," + item.Groups[2].Value : "") + (item.Groups[3].Success ? ":" + item.Groups[3].Value : "") + "}";
            if (!oneItem.TryGetValue(spec, out var one))
            {
                one = CompositeFormat.Parse("{0" + spec);
                oneItem[spec] = one;
            }

            try
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, one, values[index]);
            }
            catch (FormatException e)
            {
                throw new PsError("FormatException", e.Message);
            }

            this.CheckLength(sb.Length);
            i = close;
        }

        return this.Str(sb.ToString());
    }

    private string Join(object? items, string separator)
    {
        return this.Str(this.JoinText(this.Enumerate(items), separator, ""));
    }

    private object?[] Split(object? input, object? pattern, bool caseSensitive)
    {
        var re = this.Pattern(this.ToStr(this.Enumerate(pattern).FirstOrDefault()), caseSensitive);
        var result = this.Enumerate(input).SelectMany(x => re.Split(this.ToStr(x))).Select(p => (object?)this.Piece(p)).ToArray();
        this.Charge(8L * result.Length);
        return result;
    }

    private object? Replace(object? input, object? operands, bool caseSensitive)
    {
        var ops = this.Enumerate(operands).ToList();
        var re = this.Pattern(this.ToStr(ops.FirstOrDefault()), caseSensitive);
        string replacement = ops.Count > 1 ? this.ToStr(ops[1]) : "";

        // The groups a replacement names ($1, ${name}, $&) and the whole-input ones ($_, $`, $'): a replacement such as
        // '$1' repeated a thousand times would expand far past the limit inside one m.Result, so each match's expansion is
        // bounded from the groups' lengths before it is made.
        var refs = s_replacementRefs.Matches(replacement).Select(r => r.Groups[1].Value.Trim('{', '}')).ToList();
        string One(object? x)
        {
            long length = 0;
            string s = this.ToStr(x);
            var result = re.Replace(s, m =>
            {
                long expanded = replacement.Length;
                foreach (var name in refs)
                {
                    expanded += name switch
                    {
                        "&" or "0" => m.Length,
                        "_" or "`" or "'" or "+" => s.Length,
                        "$" => 0,
                        _ => m.Groups[name].Length,
                    };
                }

                this.CheckLength(s.Length + length + expanded);
                var r = m.Result(replacement);
                length += r.Length;
                this.CheckLength(s.Length + length); // Each piece is checked, so a growing result stops at the limit.
                return r;
            });
            return this.Str(result);
        }

        if (input is IList<object?> list)
        {
            this.Charge(8L * list.Count);
            return this.Enumerate(list).Select(One).Cast<object?>().ToArray();
        }

        return One(input);
    }

    private async Task<object?> UnaryAsync(UnaryExpressionAst u)
    {
        if (u.TokenKind is TokenKind.PlusPlus or TokenKind.MinusMinus or TokenKind.PostfixPlusPlus or TokenKind.PostfixMinusMinus)
        {
            var before = await this.EvalAsync(u.Child).ConfigureAwait(false);
            var after = this.Arith(before, 1, u.TokenKind is TokenKind.PlusPlus or TokenKind.PostfixPlusPlus ? TokenKind.Plus : TokenKind.Minus);
            await this.StoreAsync(u.Child, after).ConfigureAwait(false);
            return u.TokenKind is TokenKind.PlusPlus or TokenKind.MinusMinus ? after : before;
        }

        var value = await this.EvalAsync(u.Child).ConfigureAwait(false);
        return u.TokenKind switch
        {
            TokenKind.Not or TokenKind.Exclaim => !ToBool(value),
            TokenKind.Minus => this.Arith(0, value, TokenKind.Minus),
            TokenKind.Plus => this.Arith(0, value, TokenKind.Plus),
            TokenKind.Comma => new object?[] { value },
            TokenKind.Bnot => Bitwise(TokenKind.Bxor, ToLong(value), -1),
            TokenKind.Join => this.Join(value, ""),
            TokenKind.Isplit or TokenKind.Csplit => this.Enumerate(value).SelectMany(x => this.ToStr(x).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Select(p => (object?)this.Piece(p)).ToArray(),
            _ => throw new PsError("NotSupported", $"The operator {u.TokenKind} is not supported."),
        };
    }

    // ---------- conversions ----------

    /// <summary>
    /// Gives a value's items: an array's elements, or the value itself. Every operator, cmdlet and conversion walks
    /// collections through this, and each element checks the call's cancellation (<see cref="WalkStep"/>).
    /// </summary>
    internal IEnumerable<object?> Enumerate(object? value)
    {
        if (value is not IList<object?> list)
        {
            yield return value;
            yield break;
        }

        for (int i = 0; i < list.Count; i++)
        {
            this.WalkStep();
            yield return list[i];
        }
    }

    internal static bool ToBool(object? v)
    {
        // A one-element array is as true as its element; an array that holds itself would loop, so the walk is bounded.
        for (int depth = 0; v is IList<object?> { Count: 1 } one; depth++)
        {
            if (depth > MaxValueDepth)
            {
                throw TooDeep();
            }

            v = one[0];
        }

        return v switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            IList<object?> { Count: 0 } => false,
            IList<object?> => true,
            _ when IsNumber(v) => ToDouble(v) != 0,
            _ => true,
        };
    }

    /// <summary>
    /// The deepest that arrays and objects are walked (100): deeper, the value holds itself or nearly so.
    /// </summary>
    internal const int MaxValueDepth = 100;

    internal static LimitExceeded TooDeep() =>
        new($"pwsh: a value nests more than {MaxValueDepth} levels deep (an array or object may contain itself)", "nesting");

    internal static bool IsNumber(object? v) => v is int or long or double or float or decimal or byte or short;

    internal static bool TryNumber(object? v, out object number)
    {
        switch (v)
        {
            case null:
                number = 0L;
                return true;
            case int or long or byte or short:
                number = System.Convert.ToInt64(v, CultureInfo.InvariantCulture);
                return true;
            case double or float or decimal:
                number = System.Convert.ToDouble(v, CultureInfo.InvariantCulture);
                return true;
            case bool b:
                number = b ? 1L : 0L;
                return true;
            case char c:
                number = (long)c;
                return true;
            case string s:
                s = s.Trim();
                if (s.Length == 0)
                {
                    number = 0L;
                    return true;
                }

                if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase) && long.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
                {
                    number = hex;
                    return true;
                }

                if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l))
                {
                    number = l;
                    return true;
                }

                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    number = d;
                    return true;
                }

                break;
            default:
                break;
        }

        number = 0L;
        return false;
    }

    internal static double ToDouble(object? v) => TryNumber(v, out var n) ? System.Convert.ToDouble(n, CultureInfo.InvariantCulture) : throw new PsError("RuntimeException", "The value is not a number.");

    internal static long ToLong(object? v)
    {
        if (!TryNumber(v, out var n))
        {
            throw new PsError("RuntimeException", "The value is not a number.");
        }

        if (n is double d)
        {
            if (double.IsNaN(d) || d >= long.MaxValue || d <= long.MinValue)
            {
                throw new PsError("RuntimeException", "The number is out of range.");
            }

            return (long)Math.Round(d, MidpointRounding.ToEven);
        }

        return (long)n;
    }

    /// <summary>
    /// Converts a value to text as PowerShell does: arrays joined with spaces, booleans as True and False, numbers in the
    /// invariant culture.
    /// </summary>
    internal string ToStr(object? v)
    {
        // The text of a one-element array is its element's text: unwrapped without a copy (bounded, as ToBool is).
        for (int depth = 0; v is IList<object?> { Count: 1 } one; depth++)
        {
            if (depth > MaxValueDepth)
            {
                throw TooDeep();
            }

            v = one[0];
        }

        return v switch
        {
            null => "",
            string s => s,
            IList<object?> or PsObject { Text: null, IsHashtable: false } => this.JoinText([v], "", ""),
            _ => Scalar(v),
        };
    }

    /// <summary>
    /// Converts a value that holds no other values to text. Doubles show 15 significant digits, as PowerShell shows them
    /// (<c>0.1 + 0.2</c> is 0.3).
    /// </summary>
    private static string Scalar(object v) => v switch
    {
        bool b => b ? "True" : "False",
        double d => d.ToString("G15", CultureInfo.InvariantCulture),
        DateTime t => t.ToString("MM/dd/yyyy HH:mm:ss", CultureInfo.InvariantCulture),
        PsObject o => o.Text ?? "System.Collections.Hashtable",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    /// <summary>
    /// Builds the text of values, each followed by <paramref name="suffix"/> and separated by <paramref name="separator"/>.
    /// Arrays and objects inside are walked at most <see cref="MaxValueDepth"/> deep; the text is checked against
    /// <see cref="ShellOptions.MaxStringBytes"/> as it grows and the call's cancellation every thousand values, so a value
    /// that holds itself, or shares one array many times over, stops at a limit instead of running away.
    /// </summary>
    internal string JoinText(IEnumerable<object?> items, string separator, string suffix)
    {
        var sb = new StringBuilder();
        bool first = true;
        foreach (var item in items)
        {
            if (!first)
            {
                sb.Append(separator);
            }

            first = false;
            this.AppendText(sb, item, 0);
            sb.Append(suffix);
            this.CheckLength(sb.Length);
        }

        return sb.ToString();
    }

    private void AppendText(StringBuilder sb, object? v, int depth)
    {
        if (depth > MaxValueDepth)
        {
            throw TooDeep();
        }

        this.WalkStep();

        switch (v)
        {
            case null:
                return;
            case string s:
                sb.Append(s);
                break;
            case IList<object?> list:
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(' ');
                    }

                    this.AppendText(sb, list[i], depth + 1);
                }

                break;
            case PsObject { Text: null, IsHashtable: false } o:
                sb.Append("@{");
                int n = 0;
                foreach (var (key, value) in o.Pairs)
                {
                    sb.Append(n++ > 0 ? "; " : "").Append(key).Append('=');
                    this.AppendText(sb, value, depth + 1);
                }

                sb.Append('}');
                break;
            default:
                sb.Append(Scalar(v));
                break;
        }

        this.CheckLength(sb.Length);
    }

    private string TypeOperand(object? right) => right is string s ? s.Trim('[', ']') : this.ToStr(right);

    private bool IsType(object? value, string type) => TypeKey(type).ToLowerInvariant() switch
    {
        "int" or "int32" => value is int,
        "long" or "int64" => value is long,
        "double" => value is double,
        "string" => value is string,
        "bool" or "boolean" => value is bool,
        "char" => value is char,
        "array" or "object[]" => value is IList<object?>,
        "hashtable" => value is PsObject { IsHashtable: true },
        "pscustomobject" or "psobject" => value is PsObject { IsHashtable: false },
        "object" => value != null,
        _ => throw new PsError("NotSupported", $"the type [{type}] is not available."),
    };

    internal object? Convert(object? value, string type)
    {
        string key = TypeKey(type).ToLowerInvariant();
        if (!s_types.Contains(key))
        {
            throw new PsError("NotSupported", $"the type [{type}] is not available.");
        }

        try
        {
            switch (key)
            {
                case "int":
                case "int32":
                {
                    long l = ToLong(value);
                    return l is >= int.MinValue and <= int.MaxValue ? (int)l : throw new PsError("RuntimeException", $"Cannot convert value \"{this.ToStr(value)}\" to type \"System.Int32\".");
                }

                case "long":
                case "int64":
                    return ToLong(value);
                case "double":
                case "decimal":
                    return ToDouble(value);
                case "string":
                    return value == null ? "" : this.Str(this.ToStr(value));
                case "bool":
                case "boolean":
                case "switch":
                    return ToBool(value);
                case "char":
                {
                    if (value is string { Length: 1 } one)
                    {
                        return one[0];
                    }

                    long code = value is char c ? c : ToLong(value);
                    return code is >= char.MinValue and <= char.MaxValue
                        ? (char)code
                        : throw new PsError("RuntimeException", $"Cannot convert value \"{this.ToStr(value)}\" to type \"System.Char\".");
                }
                case "array":
                case "object[]":
                    return this.Counted(this.Enumerate(value).ToArray());
                case "string[]":
                    return this.Enumerate(value).Select(v => (object?)this.Str(this.ToStr(v))).ToArray();
                case "int[]":
                    return this.Counted(this.Enumerate(value).Select(v => (object?)(int)ToLong(v)).ToArray());
                case "hashtable":
                case "ordered":
                    return value is PsObject h ? h.Clone(true) : throw new PsError("RuntimeException", "Cannot convert the value to a hashtable.");
                case "pscustomobject":
                case "psobject":
                    return value is PsObject { IsHashtable: true } t ? t.Clone(false) : value;
                case "void":
                    return null;
                case "object":
                    return value;
                default:
                    throw new PsError("NotSupported", $"the type [{type}] can't be used as a conversion.");
            }
        }
        catch (PsError)
        {
            throw;
        }
        catch (Exception e) when (e is FormatException or OverflowException or InvalidCastException)
        {
            throw new PsError("RuntimeException", $"Cannot convert value \"{this.ToStr(value)}\" to type \"{type}\".");
        }
    }

    // ---------- members and methods ----------

    internal object? GetMember(object? target, string name, int depth = 0)
    {
        if (depth > MaxValueDepth)
        {
            throw TooDeep();
        }

        this.WalkStep();
        switch (target)
        {
            case PsObject o when o.IsHashtable:
                if (o.Has(name))
                {
                    return o.Get(name);
                }

                return name.ToLowerInvariant() switch
                {
                    "count" => o.Count,
                    "keys" => this.Counted(o.Names.Cast<object?>().ToArray()),
                    "values" => this.Counted(o.Pairs.Select(kv => kv.Value).ToArray()),
                    _ => null,
                };
            case PsObject o:
                return o.Get(name);
            case string s when name.Equals("Length", StringComparison.OrdinalIgnoreCase):
                return s.Length;
            case IList<object?> list:
                if (name.Equals("Count", StringComparison.OrdinalIgnoreCase) || name.Equals("Length", StringComparison.OrdinalIgnoreCase))
                {
                    return list.Count;
                }

                // Member access on an array reads the member of each element.
                var values = list.Select(x => this.GetMember(x, name, depth + 1)).Where(x => x != null).ToArray();
                this.Charge(8L * values.Length); // Each level is a new array, even over shared elements.
                return values.Length == 1 ? values[0] : values;
            case null:
                return name.Equals("Count", StringComparison.OrdinalIgnoreCase) || name.Equals("Length", StringComparison.OrdinalIgnoreCase) ? 0 : null;
            case DateTime t:
                return name.ToLowerInvariant() switch
                {
                    "year" => t.Year,
                    "month" => t.Month,
                    "day" => t.Day,
                    "hour" => t.Hour,
                    "minute" => t.Minute,
                    "second" => t.Second,
                    _ => null,
                };
            default:
                return name.Equals("Count", StringComparison.OrdinalIgnoreCase) ? 1 : null;
        }
    }

    private object? Index(object? target, object? index)
    {
        if (index is IList<object?> many)
        {
            // A slice: each index is one value (an array inside the index is not an index).
            return this.Counted(this.Enumerate(many).Select(i => i is IList<object?> ? throw new PsError("RuntimeException", "An array can't be used as one index.") : this.Index(target, i)).ToArray());
        }

        switch (target)
        {
            case PsObject { IsHashtable: true } h:
                return h.Get(this.ToStr(index));
            case string s:
            {
                long i = ToLong(index);
                i = i < 0 ? s.Length + i : i;
                return i >= 0 && i < s.Length ? s[(int)i] : null;
            }

            case IList<object?> list:
            {
                long i = ToLong(index);
                i = i < 0 ? list.Count + i : i;
                return i >= 0 && i < list.Count ? list[(int)i] : null;
            }

            case null:
                throw new PsError("RuntimeException", "Cannot index into a null array.");
            default:
                return ToLong(index) == 0 ? target : null;
        }
    }

    private object? CallMethod(object? target, string method, List<object?> args)
    {
        string m = method.ToLowerInvariant();
        string Arg(int i) => i < args.Count ? this.ToStr(args[i]) : throw new PsError("MethodException", $"Cannot find an overload for \"{method}\" and the argument count: \"{args.Count}\".");
        int Int(int i) => i < args.Count ? (int)ToLong(args[i]) : throw new PsError("MethodException", $"Cannot find an overload for \"{method}\" and the argument count: \"{args.Count}\".");
        try
        {
            switch (target)
            {
                case string s:
                    return m switch
                    {
                        "toupper" or "toupperinvariant" => this.Str(s.ToUpperInvariant()),
                        "tolower" or "tolowerinvariant" => this.Str(s.ToLowerInvariant()),
                        "trim" => this.Str(args.Count == 0 ? s.Trim() : s.Trim(Arg(0).ToCharArray())),
                        "trimstart" => this.Str(args.Count == 0 ? s.TrimStart() : s.TrimStart(Arg(0).ToCharArray())),
                        "trimend" => this.Str(args.Count == 0 ? s.TrimEnd() : s.TrimEnd(Arg(0).ToCharArray())),
                        "split" => this.SplitMethod(s, args),
                        "replace" => this.Str(this.ReplaceLiteral(s, Arg(0), args.Count > 1 ? Arg(1) : "")),
                        "contains" => s.Contains(Arg(0), StringComparison.Ordinal),
                        "startswith" => s.StartsWith(Arg(0), StringComparison.Ordinal),
                        "endswith" => s.EndsWith(Arg(0), StringComparison.Ordinal),
                        "indexof" => s.IndexOf(Arg(0), StringComparison.Ordinal),
                        "lastindexof" => s.LastIndexOf(Arg(0), StringComparison.Ordinal),
                        "substring" => this.Str(args.Count > 1 ? s.Substring(Int(0), Int(1)) : s.Substring(Int(0))),
                        "padleft" => this.Pad(s, Int(0), args.Count > 1 ? Arg(1)[0] : ' ', left: true),
                        "padright" => this.Pad(s, Int(0), args.Count > 1 ? Arg(1)[0] : ' ', left: false),
                        "tostring" => s,
                        "equals" => s.Equals(Arg(0), StringComparison.Ordinal),
                        "tochararray" => this.Counted(s.Select(c => (object?)c).ToArray(), 32),
                        _ => throw this.NoMethod(target, method),
                    };
                case PsObject { IsHashtable: true } h:
                    switch (m)
                    {
                        case "containskey":
                        case "contains":
                            return h.Has(Arg(0));
                        case "add":
                            if (h.Has(Arg(0)))
                            {
                                throw new PsError("MethodInvocationException", $"Item has already been added. Key in dictionary: '{Arg(0)}'");
                            }

                            this.Charge(64);
                            this.Retain(Arg(0));
                            this.Retain(args.Count > 1 ? args[1] : null);
                            h.Set(Arg(0), args.Count > 1 ? args[1] : null);
                            return null;
                        case "remove":
                            h.Remove(Arg(0));
                            return null;
                        case "clone":
                            return h.Clone(true);
                        default:
                            throw this.NoMethod(target, method);
                    }

                case IList<object?> list:
                    return m switch
                    {
                        "contains" => this.Enumerate(list).Any(x => this.PsEquals(x, args.FirstOrDefault(), true)),
                        "indexof" => this.Enumerate(list).Select((x, i) => (x, i)).FirstOrDefault(p => this.PsEquals(p.x, args.FirstOrDefault(), true), (null, -1)).Item2,
                        _ => throw this.NoMethod(target, method),
                    };
                case DateTime t when m == "tostring":
                    return args.Count == 0 ? this.ToStr(t) : this.Str(t.ToString(this.CheckedFormat(Arg(0)), CultureInfo.InvariantCulture));
                case not null when IsNumber(target) && m == "tostring":
                    return args.Count == 0 ? this.ToStr(target) : this.Str(((IFormattable)target).ToString(this.CheckedFormat(Arg(0)), CultureInfo.InvariantCulture));
                case not null when m == "tostring":
                    return this.Str(this.ToStr(target));
                default:
                    throw this.NoMethod(target, method);
            }
        }
        catch (ArgumentException e)
        {
            throw new PsError("MethodInvocationException", $"Exception calling \"{method}\": {e.Message}");
        }
    }

    private string CheckedFormat(string format) => Regex.IsMatch(format, @"\d{6,}") ? throw new PsError("FormatException", "A number in the format is too large.") : format;

    private string Pad(string s, int width, char with, bool left)
    {
        this.CheckLength(width);
        return this.Str(left ? s.PadLeft(width, with) : s.PadRight(width, with));
    }

    private string ReplaceLiteral(string s, string find, string with)
    {
        if (find.Length == 0)
        {
            throw new PsError("MethodInvocationException", "Exception calling \"Replace\": String cannot be of zero length.");
        }

        long count = (s.Length - s.Replace(find, "", StringComparison.Ordinal).Length) / find.Length;
        this.CheckLength(s.Length + (count * (with.Length - (long)find.Length)));
        return s.Replace(find, with, StringComparison.Ordinal);
    }

    private object?[] SplitMethod(string s, List<object?> args)
    {
        int count = args.Count > 1 && IsNumber(args[1]) ? (int)Math.Clamp(ToLong(args[1]), 0, int.MaxValue) : int.MaxValue;
        string[] parts = args.Count == 0
            ? s.Split((char[]?)null)
            : args[0] is IList<object?> seps
                ? s.Split(seps.Select(this.ToStr).ToArray(), count, StringSplitOptions.None)
                : s.Split(this.ToStr(args[0]).ToCharArray(), count);
        return this.Counted(parts.Select(p => (object?)this.Piece(p)).ToArray(), 0);
    }

    private PsError NoMethod(object? target, string method) => new("NotSupported", $"The method \"{method}\" is not available on a {KindOf(target)} value in Topwater's PowerShell.");

    private static string KindOf(object? v) => v switch
    {
        null => "null",
        string => "string",
        IList<object?> => "array",
        PsObject { IsHashtable: true } => "hashtable",
        PsObject => "object",
        _ when IsNumber(v) => "number",
        _ => v.GetType().Name.ToLowerInvariant(),
    };

    private object? CallStatic(string type, string member, List<object?>? args)
    {
        string t = TypeKey(type).ToLowerInvariant(), m = member.ToLowerInvariant();
        double Num(int i) => args != null && i < args.Count ? ToDouble(args[i]) : throw new PsError("MethodException", $"[{type}]::{member} needs more arguments.");
        if (t == "math")
        {
            return (m, args?.Count) switch
            {
                ("pi", null) => Math.PI,
                ("e", null) => Math.E,
                ("abs", 1) => IsNumber(args![0]) && args[0] is not double ? Math.Abs(ToLong(args[0])) : Math.Abs(Num(0)),
                ("max", 2) => this.Order(args![0], args[1]) >= 0 ? args[0] : args[1],
                ("min", 2) => this.Order(args![0], args[1]) <= 0 ? args[0] : args[1],
                ("round", 1) => Math.Round(Num(0), MidpointRounding.ToEven),
                ("round", 2) => Math.Round(Num(0), Math.Clamp((int)Num(1), 0, 15), MidpointRounding.ToEven),
                ("floor", 1) => Math.Floor(Num(0)),
                ("ceiling", 1) => Math.Ceiling(Num(0)),
                ("truncate", 1) => Math.Truncate(Num(0)),
                ("sqrt", 1) => Math.Sqrt(Num(0)),
                ("pow", 2) => Math.Pow(Num(0), Num(1)),
                ("log", 1) => Math.Log(Num(0)),
                ("log10", 1) => Math.Log10(Num(0)),
                _ => throw new PsError("NotSupported", $"[math]::{member} is not available in Topwater's PowerShell."),
            };
        }

        if (t == "string")
        {
            return (m, args?.Count) switch
            {
                ("empty", null) => "",
                ("isnullorempty", 1) => args![0] == null || this.ToStr(args[0]).Length == 0,
                ("isnullorwhitespace", 1) => string.IsNullOrWhiteSpace(this.ToStr(args![0])),
                ("join", >= 2) => this.Join(args!.Count == 2 ? args[1] : args.Skip(1).ToArray(), this.ToStr(args[0])),
                ("concat", _) when args != null => this.Join(args.ToArray(), ""),
                _ => throw new PsError("NotSupported", $"[string]::{member} is not available in Topwater's PowerShell."),
            };
        }

        if (t is "int" or "int32" or "long" or "int64" && args == null && m is "maxvalue" or "minvalue")
        {
            bool isInt = t is "int" or "int32";
            return m == "maxvalue" ? (isInt ? int.MaxValue : long.MaxValue) : (isInt ? int.MinValue : long.MinValue);
        }

        throw new PsError("NotSupported", $"[{type}]::{member} is not available in Topwater's PowerShell.");
    }

    // ---------- patterns ----------

    /// <summary>
    /// Builds a regular expression with the shell's match timeout, cut to the time the call has left.
    /// </summary>
    internal Regex Pattern(string pattern, bool caseSensitive)
    {
        try
        {
            return this._shell.Timed(Glob.Cached(pattern, (caseSensitive ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, Shell.RegexTimeout));
        }
        catch (ArgumentException e)
        {
            throw new PsError("RuntimeException", $"The regular expression pattern {pattern} is not valid: {e.Message}");
        }
    }

    /// <summary>
    /// Builds the regular expression for a PowerShell wildcard: <c>*</c>, <c>?</c> and <c>[...]</c>, matching the whole text.
    /// </summary>
    internal Regex Wildcard(string pattern, bool caseSensitive)
    {
        var sb = new StringBuilder("^");
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '`' && i + 1 < pattern.Length)
            {
                sb.Append(System.Text.RegularExpressions.Regex.Escape(pattern[++i].ToString()));
            }
            else if (c == '*')
            {
                sb.Append(".*");
            }
            else if (c == '?')
            {
                sb.Append('.');
            }
            else if (c == '[' && pattern.IndexOf(']', i + 1) is int close and > 0)
            {
                sb.Append('[').Append(pattern[(i + 1)..close].Replace("\\", "\\\\", StringComparison.Ordinal)).Append(']');
                i = close;
            }
            else
            {
                sb.Append(System.Text.RegularExpressions.Regex.Escape(c.ToString()));
            }
        }

        return this.Pattern(sb.Append('$').ToString(), caseSensitive);
    }

    /// <summary>
    /// Charges a new string a split made (its characters and its slot in the result) and returns it.
    /// </summary>
    /// <summary>
    /// Charges a new array (each slot, plus <paramref name="each"/> bytes per element for what it boxes) and returns it.
    /// </summary>
    private object?[] Counted(object?[] items, long each = 0)
    {
        this.Charge((8 + each) * items.Length);
        return items;
    }

    private string Piece(string s)
    {
        this.Charge(2L * s.Length + 8);
        return this.Charged(s);
    }

    internal static bool HasWildcard(string s) => s.IndexOfAny(['*', '?', '[']) >= 0;
}

/// <summary>
/// Holds an array that <c>+=</c> grows in place while one variable holds it.
/// </summary>
internal sealed class PsList : List<object?>
{
    public PsList(IEnumerable<object?> items)
        : base(items)
    {
    }
}
