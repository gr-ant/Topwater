// Copyright (c) Grant Miller. Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.Linq;

namespace Topwater.Containers;

/// <summary>
/// Describes something that was not carried over by an export or import, and why.
/// </summary>
/// <param name="What">The thing that was left behind, such as a path.</param>
/// <param name="Why">The reason it was left behind.</param>
public sealed record ContainerReportItem(string What, string Why)
{
    /// <summary>
    /// Returns the item as <c>what: why</c>.
    /// </summary>
    /// <returns>The thing left behind, a colon and the reason.</returns>
    public override string ToString() => $"{this.What}: {this.Why}";
}

/// <summary>
/// Describes what an export or import carried over and what it could not.
/// </summary>
/// <remarks>
/// See docs/containers.md.
/// </remarks>
public sealed class ContainerReport
{
    internal readonly List<string> _carried = [], _deleted = [];
    internal readonly List<ContainerReportItem> _notCarried = [];

    /// <summary>
    /// Gets the paths written: into the image's layer for an export, or into the Topwater machine for an import.
    /// </summary>
    public IReadOnlyList<string> Carried => this._carried;
    /// <summary>
    /// Gets the paths removed because the source machine had deleted them.
    /// </summary>
    public IReadOnlyList<string> Deleted => this._deleted;
    /// <summary>
    /// Gets everything that was left behind, each with the reason.
    /// </summary>
    public IReadOnlyList<ContainerReportItem> NotCarried => this._notCarried;

    internal void Skip(string what, string why) => this._notCarried.Add(new(what, why));

    /// <summary>
    /// Returns the counts, followed by one line for each thing that was not carried.
    /// </summary>
    /// <returns>A summary of the report.</returns>
    public override string ToString() =>
        $"{this.Carried.Count} paths carried, {this.Deleted.Count} deleted, {this.NotCarried.Count} not carried"
        + string.Concat(this.NotCarried.Select(i => "\n  " + i));
}

/// <summary>
/// The exception thrown when a docker command fails.
/// </summary>
/// <param name="message">The message that describes the failure.</param>
public sealed class ContainerException(string message) : Exception(message);
