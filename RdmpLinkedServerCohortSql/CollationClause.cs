// Copyright (c) The University of Dundee 2026
// This file is part of the RDMP linked-server cohort SQL plugin.
// Licensed under the GNU General Public License v3 or later, as RDMP itself. See <https://www.gnu.org/licenses/>.

using System.Text.RegularExpressions;
using Rdmp.Core.Curation.Data.Aggregation;

namespace RdmpLinkedServerCohortSql;

/// <summary>
/// Decides whether the identifier of a set on a linked server needs COLLATE to compare with the home identifier. It adds
/// the home column's collation only when both are plain text columns with different collations recorded in the catalogue.
/// </summary>
internal static class CollationClause
{
    internal static bool IsPlain(AggregateDimension dimension) => dimension.ColumnInfo != null &&
        string.Equals(dimension.SelectSQL?.Trim(), dimension.ColumnInfo.Name, StringComparison.Ordinal);

    public static string Decide(AggregateDimension home, AggregateDimension remote)
    {
        if (!IsPlain(home) || !IsPlain(remote)) return null;
        var a = home.ColumnInfo;
        var b = remote.ColumnInfo;
        if (string.IsNullOrWhiteSpace(a.Collation) || string.IsNullOrWhiteSpace(b.Collation) ||
            string.Equals(a.Collation, b.Collation, StringComparison.OrdinalIgnoreCase)) return null;
        if (string.IsNullOrWhiteSpace(a.Data_type) || string.IsNullOrWhiteSpace(b.Data_type)) return null;
        var translator = a.TableInfo.GetQuerySyntaxHelper().TypeTranslater;
        return translator.TryGetCSharpTypeForSQLDBType(a.Data_type) == typeof(string) &&
               translator.TryGetCSharpTypeForSQLDBType(b.Data_type) == typeof(string)
            ? " COLLATE " + a.Collation : null;
    }

    /// <summary>True for a plain column whose type in the catalogue is a character type (<see cref="IsCharacterType"/>).</summary>
    internal static bool IsPlainText(AggregateDimension dimension) => IsPlain(dimension) && IsCharacterType(dimension.ColumnInfo.Data_type);

    /// <summary>
    /// True for char, varchar, nchar, nvarchar and sysname, with or without a length. SQL Server accepts COLLATE on these
    /// types and can combine them with UNION, INTERSECT and EXCEPT. It refuses COLLATE on xml (error 447), and it cannot
    /// combine text or ntext columns with those operators (error 5335), so those types do not count. The whole type must
    /// match: a user-defined type named varchar_key can be a number.
    /// </summary>
    internal static bool IsCharacterType(string type) => type != null && CharacterType.IsMatch(type);

    private static readonly Regex CharacterType = new(@"^\s*\[?(char|varchar|nchar|nvarchar|sysname)\]?\s*(\(\s*(\d+|max)\s*\))?\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// True for a plain column that the catalogue records with a type that is not a character type, and with no collation:
    /// a number, a date, a uniqueidentifier, or a user-defined type over one of them. SQL Server converts text to such a
    /// type before it compares, so collations play no part where such a set is compared.
    /// </summary>
    internal static bool IsRecordedAsAnotherType(AggregateDimension dimension) => IsPlain(dimension) &&
        !string.IsNullOrWhiteSpace(dimension.ColumnInfo.Data_type) && !IsCharacterType(dimension.ColumnInfo.Data_type) &&
        string.IsNullOrWhiteSpace(dimension.ColumnInfo.Collation);

    /// <summary>The collation the catalogue records for a plain text column, else null.</summary>
    internal static string Recorded(AggregateDimension dimension) =>
        IsPlainText(dimension) && !string.IsNullOrWhiteSpace(dimension.ColumnInfo.Collation) ? dimension.ColumnInfo.Collation.Trim() : null;

    /// <summary>
    /// Staged script only. Decides whether the last statement, which combines the temp tables, must read identifiers under
    /// one collation. It does when the catalogue records different collations for two of them, because SQL Server refuses to
    /// combine such columns. Returns null when the recorded collations agree. The caller first rules out the cohorts that
    /// SQL Server may be able to combine as they are.
    /// </summary>
    /// <param name="first">The identifier of the first set, the one that decides the home server.</param>
    /// <param name="identifiers">The identifier of every set, in the order the cohort combines them.</param>
    internal static StagedIdentifierCollation DecideStaged(AggregateDimension first, IReadOnlyList<AggregateDimension> identifiers)
    {
        var recorded = identifiers.Where(d => Recorded(d) != null).ToArray();
        var home = Recorded(first);
        if (home != null)
        {
            // The first set's collation is known, so a set that differs from it reads under that collation.
            var other = recorded.FirstOrDefault(d => !Same(Recorded(d), home));
            return other == null ? null : new StagedIdentifierCollation(home, false, first, other);
        }
        var a = recorded.FirstOrDefault();
        var b = recorded.FirstOrDefault(d => !Same(Recorded(d), Recorded(a)));
        return b == null ? null : new StagedIdentifierCollation("DATABASE_DEFAULT", true, a, b);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// The collation under which the staged script's last statement reads identifiers, and the two identifiers whose recorded
/// collations differ. <see cref="HomeDatabaseDefault"/> is true when the catalogue records no collation for
/// the first set's identifier, so the script uses the home database's default collation.
/// </summary>
internal sealed record StagedIdentifierCollation(string Collation, bool HomeDatabaseDefault, AggregateDimension A, AggregateDimension B)
{
    /// <summary>The COLLATE clause for one set's identifier when the last statement reads it, or null for none.</summary>
    internal string For(AggregateDimension identifier)
    {
        // With the home database's default, every plain text identifier gets the clause, so that all of them agree. With the
        // first set's collation, only an identifier recorded as different gets it.
        var needs = HomeDatabaseDefault
            ? CollationClause.IsPlainText(identifier)
            : CollationClause.Recorded(identifier) is { } recorded && !string.Equals(recorded, Collation, StringComparison.OrdinalIgnoreCase);
        return needs ? " COLLATE " + Collation : null;
    }
}
