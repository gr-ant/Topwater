// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Management.Automation.Language;

namespace Topwater.PowerShell;

/// <summary>
/// Holds a hashtable or a custom object: named values in the order they were added, names compared without case.
/// </summary>
internal sealed class PsObject
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _names = [];

    public PsObject(bool isHashtable)
    {
        this.IsHashtable = isHashtable;
    }

    /// <summary>
    /// Gets a value that is <see langword="true"/> for <c>@{...}</c> and <see langword="false"/> for an object.
    /// </summary>
    public bool IsHashtable { get; }

    /// <summary>
    /// Gets or sets the kind of object, for display (<c>File</c>, <c>Directory</c>, <c>Error</c>, <c>Match</c>).
    /// </summary>
    public string Kind { get; init; } = "";

    /// <summary>
    /// Gets or sets the text the object converts to, or <see langword="null"/> for the default.
    /// </summary>
    public string? Text { get; init; }

    public IReadOnlyList<string> Names => this._names;

    public int Count => this._names.Count;

    public bool Has(string name) => this._values.ContainsKey(name);

    public object? Get(string name) => this._values.GetValueOrDefault(name);

    public void Set(string name, object? value)
    {
        if (!this._values.ContainsKey(name))
        {
            this._names.Add(name);
        }

        this._values[name] = value;
    }

    public bool Remove(string name)
    {
        if (!this._values.Remove(name))
        {
            return false;
        }

        this._names.RemoveAll(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase));
        return true;
    }

    public PsObject Clone(bool isHashtable)
    {
        var copy = new PsObject(isHashtable);
        foreach (var n in this._names)
        {
            copy.Set(n, this._values[n]);
        }

        return copy;
    }

    public IEnumerable<KeyValuePair<string, object?>> Pairs => this._names.Select(n => new KeyValuePair<string, object?>(n, this._values[n]));
}

/// <summary>
/// Holds a script block value: <c>{ ... }</c>.
/// </summary>
internal sealed record ScriptBlockValue(ScriptBlockAst Ast)
{
    public override string ToString() => this.Ast.Extent.Text.Length >= 2 ? this.Ast.Extent.Text[1..^1] : this.Ast.Extent.Text;
}

/// <summary>
/// Signals a terminating error: a <c>throw</c>, a failure under <c>-ErrorAction Stop</c>, or one the evaluator raises.
/// </summary>
internal sealed class PsError(string source, string message, object? target = null) : Exception(message)
{
    /// <summary>
    /// Gets the name the error is reported under (<c>Get-Content</c>, <c>Exception</c>, a command name).
    /// </summary>
    public string Command { get; } = source;

    /// <summary>
    /// Gets the value a <c>throw</c> threw, or <see langword="null"/>.
    /// </summary>
    public object? Target { get; } = target;

    /// <summary>
    /// Gets a value that is <see langword="true"/> for an error that ends the script unless a <c>try</c> catches it, and
    /// <see langword="false"/> for one that ends only its statement.
    /// </summary>
    public bool Terminating { get; init; }

    public PsObject Record()
    {
        var exception = new PsObject(false) { Text = this.Message };
        exception.Set("Message", this.Message);
        var record = new PsObject(false) { Kind = "Error", Text = this.Message };
        record.Set("Exception", exception);
        record.Set("TargetObject", this.Target);
        return record;
    }
}

/// <summary>
/// Ends a script: <c>exit</c>.
/// </summary>
internal sealed class ExitScript(int code) : Exception
{
    public int Code { get; } = code;
}

/// <summary>
/// Leaves a function or script block: <c>return</c>.
/// </summary>
internal sealed class ReturnFlow : Exception;

/// <summary>
/// Leaves or continues a loop: <c>break</c> and <c>continue</c>.
/// </summary>
internal sealed class LoopFlow(bool isBreak) : Exception
{
    public bool IsBreak { get; } = isBreak;
}

/// <summary>
/// Holds one scope's variables; a function call or <c>&amp; { }</c> makes a child scope that reads its parents'.
/// </summary>
internal sealed class Scope(Scope? parent)
{
    public Scope? Parent { get; } = parent;

    public Dictionary<string, object?> Variables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool TryGet(string name, out object? value)
    {
        for (var s = this; s != null; s = s.Parent)
        {
            if (s.Variables.TryGetValue(name, out value))
            {
                return true;
            }
        }

        value = null;
        return false;
    }
}

/// <summary>
/// Holds what one tool call's <c>pwsh</c> runs have used, shared by nested <c>pwsh</c> calls so that nesting doesn't
/// multiply the limits: bytes charged to the memory budget, and loop steps.
/// </summary>
internal sealed class CallBudget
{
    public long Charged;
    public long Steps;
}
