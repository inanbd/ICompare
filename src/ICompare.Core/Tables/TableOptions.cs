using System.Collections.Immutable;

namespace ICompare.Core.Tables;

/// <summary>How to compare two tables. Columns are known by their names, so that this fits to other tables too.</summary>
public sealed record TableOptions
{
    /// <summary>True if the first row has the names of the columns. Null to look at the tables and decide.</summary>
    public bool? HasNames { get; init; }

    /// <summary>
    /// Rows that have the same values in these columns belong together, in whatever order they are. Without any,
    /// rows are compared in their order.
    /// </summary>
    public ImmutableArray<string> Keys { get; init; } = [];

    /// <summary>Columns in which differences do not count.</summary>
    public ImmutableArray<string> Ignored { get; init; } = [];

    public bool IgnoreCase { get; init; }

    /// <summary>Numbers are equal if they have the same value, like 1.5 and 1.50.</summary>
    public bool ComparesNumbersByValue { get; init; }
}
