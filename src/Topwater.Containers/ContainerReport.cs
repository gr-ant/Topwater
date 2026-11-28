// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Topwater.Containers;

/// <summary>Something that didn't make the move, and why.</summary>
public sealed record ContainerReportItem(string What, string Why)
{
    /// <summary>"what: why".</summary>
    public override string ToString() => $"{this.What}: {this.Why}";
}

/// <summary>What an export or import carried over and what it couldn't. See docs/containers.md.</summary>
public sealed class ContainerReport
{
    internal readonly List<string> _carried = [], _deleted = [];
    internal readonly List<ContainerReportItem> _notCarried = [];

    /// <summary>Paths written: into the image's layer (export) or into the Topwater machine (import).</summary>
    public IReadOnlyList<string> Carried => this._carried;
    /// <summary>Paths removed because the source machine had deleted them.</summary>
    public IReadOnlyList<string> Deleted => this._deleted;
    /// <summary>Everything left behind, each with the reason.</summary>
    public IReadOnlyList<ContainerReportItem> NotCarried => this._notCarried;

    internal void Skip(string what, string why) => this._notCarried.Add(new(what, why));

    /// <summary>The counts, then one line per thing not carried.</summary>
    public override string ToString() =>
        $"{this.Carried.Count} paths carried, {this.Deleted.Count} deleted, {this.NotCarried.Count} not carried"
        + string.Concat(this.NotCarried.Select(i => "\n  " + i));
}

/// <summary>A docker command failed.</summary>
public sealed class ContainerException(string message) : Exception(message);
