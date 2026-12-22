using System.Text.RegularExpressions;
using Doorman.Core;

namespace Doorman.SqlAnalysis;

/// <summary>
/// Oracle function calls that make a statement code, because the analysis cannot tell what they read: some run SQL given as
/// text (DBMS_XMLGEN, DBURITYPE...), others read a file or the network.
/// <list type="bullet">
/// <item>PKG.F(...) and SCHEMA.F(...) are code unless listed here: a synonym can give any name to a supplied package.</item>
/// <item>F(...) is code only when it is a built-in known to reach a table, a file or an address given as text. A function
/// of the user written that way is trusted, as a view is.</item>
/// <item>A call without arguments has no text to run, and is never code.</item>
/// </list>
/// </summary>
internal static partial class OracleFunctions
{
    /// <summary>Built-ins, called without a package, that reach a table, a file or an address given as text.</summary>
    private static readonly HashSet<string> ReachByText = new(StringComparer.Ordinal)
    {
        "DBURITYPE", "XDBURITYPE", "HTTPURITYPE", "SYS_DBURIGEN", "BFILENAME", "XMLTRANSFORM", "EXTERNAL", "OLAP_TABLE",
        "CUBE_TABLE", "SEM_MATCH", "SDO_JOIN",
    };

    private static readonly HashSet<string> XQueryFunctions = new(StringComparer.Ordinal)
    {
        "XMLQUERY", "XMLTABLE", "XMLEXISTS",
    };

    /// <summary>Supplied packages whose functions only work on their arguments.</summary>
    private static readonly HashSet<string> HarmlessPackages = new(StringComparer.Ordinal)
    {
        "DBMS_ASSERT", "DBMS_CRYPTO", "DBMS_OBFUSCATION_TOOLKIT", "DBMS_RANDOM", "DBMS_ROWID", "SDO_GEOM", "UTL_ENCODE",
        "UTL_I18N", "UTL_MATCH", "UTL_RAW", "UTL_URL",
    };

    /// <summary>Harmless functions of packages that also have others.</summary>
    private static readonly HashSet<string> HarmlessFunctions = new(StringComparer.Ordinal)
    {
        "DBMS_LOB.COMPARE", "DBMS_LOB.GETLENGTH", "DBMS_LOB.INSTR", "DBMS_LOB.SUBSTR",
        "DBMS_SESSION.IS_ROLE_ENABLED", "DBMS_UTILITY.GET_HASH_VALUE", "DBMS_UTILITY.GET_SQL_HASH",
        "DBMS_XMLGEN.CONVERT", "DBMS_XPLAN.DISPLAY_CURSOR",
        "SDO_UTIL.FROM_GEOJSON", "SDO_UTIL.FROM_WKBGEOMETRY", "SDO_UTIL.FROM_WKTGEOMETRY", "SDO_UTIL.GETNUMELEM",
        "SDO_UTIL.GETNUMVERTICES", "SDO_UTIL.GETVERTICES", "SDO_UTIL.TO_GEOJSON", "SDO_UTIL.TO_WKBGEOMETRY",
        "SDO_UTIL.TO_WKTGEOMETRY",
        "XMLTYPE.CREATEXML",
    };

    /// <summary>Types of SYS and MDSYS, written as a call: SYS.ODCINUMBERLIST(1, 2).</summary>
    private static readonly HashSet<string> SuppliedTypes = new(StringComparer.Ordinal)
    {
        "DBMS_DEBUG_VC2COLL", "ODCIDATELIST", "ODCINUMBERLIST", "ODCIRAWLIST", "ODCIVARCHAR2LIST", "SDO_DIM_ARRAY",
        "SDO_DIM_ELEMENT", "SDO_ELEM_INFO_ARRAY", "SDO_GEOMETRY", "SDO_ORDINATE_ARRAY", "SDO_POINT_TYPE", "XMLTYPE",
    };

    /// <summary>Methods of a value that take arguments: t.doc.extract('/a').</summary>
    private static readonly HashSet<string> ValueMethods = new(StringComparer.Ordinal)
    {
        "EXISTSNODE", "EXTRACT", "GETBLOBVAL", "GETCLOBVAL", "GETSTRINGVAL",
    };

    /// <summary>Whether a query or a write calls code (see the class).</summary>
    public static bool CallsCode(IReadOnlyList<Token> t, int first, int end)
    {
        for (int k = first + 1; k < end; k++)
        {
            // FROM t EXTERNAL MODIFY (LOCATION ('other.csv')) reads another file.
            if (t[k].IsWord("EXTERNAL") && k + 1 < end && t[k + 1].IsWord("MODIFY"))
            {
                return true;
            }

            if (t[k].IsPunctuation('(') && t[k - 1].IsIdentifier && IsCode(t, first, k, end))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether what is called with the '(' at <paramref name="open"/> is code.</summary>
    private static bool IsCode(IReadOnlyList<Token> t, int first, int open, int end)
    {
        if (open + 1 < end && (t[open + 1].IsPunctuation(')') || IsOuterJoinMark(t, open, end)))
        {
            return false;
        }

        int last = open - 1;
        int start = PathStart(t, first, last);
        bool remote = start - 2 >= first && t[start - 1].IsPunctuation('@') && t[start - 2].IsIdentifier; // f@link(...)
        if (remote)
        {
            last = start - 2;
            start = PathStart(t, first, last);
        }

        if (start > first && t[start - 1].IsWord("INTO"))
        {
            return false; // INSERT INTO t (a, b)
        }

        string name = Name(t[last]);
        if (start > first && t[start - 1].IsPunctuation('.'))
        {
            return name == "TRANSFORM"; // a method of the value before the dot, XMLTYPE(x).extract(...)
        }

        if (remote)
        {
            return true;
        }

        if (start == last)
        {
            return ReachByText.Contains(name) || (XQueryFunctions.Contains(name) && XQueryReachesOutside(t, open, end));
        }

        if (ValueMethods.Contains(name))
        {
            return false;
        }

        bool supplied = Name(t[start]) is "SYS" or "MDSYS";
        start += supplied ? 2 : 0;
        return (last - start) switch
        {
            0 => !(supplied && SuppliedTypes.Contains(name)),
            2 => !HarmlessPackages.Contains(Name(t[start])) && !HarmlessFunctions.Contains(Name(t[start]) + "." + name),
            _ => true,
        };
    }

    /// <summary>a.id = b.id(+)</summary>
    private static bool IsOuterJoinMark(IReadOnlyList<Token> t, int open, int end) =>
        open + 2 < end && t[open + 1].IsPunctuation('+') && t[open + 2].IsPunctuation(')');

    private static int PathStart(IReadOnlyList<Token> t, int first, int last)
    {
        int start = last;
        while (start - 2 >= first && t[start - 1].IsPunctuation('.') && t[start - 2].IsIdentifier)
        {
            start -= 2;
        }

        return start;
    }

    private static string Name(Token token) => ReferenceCollector.NormalizeIdentifier(token, DatabaseKind.Oracle);

    /// <summary>
    /// Whether the XQuery reads anything but what it is passed: fn:collection("oradb:/HR/EMP"), fn:doc, ora:view. The
    /// functions are looked for, not the address, which can be put together. The server takes only a literal there.
    /// </summary>
    private static bool XQueryReachesOutside(IReadOnlyList<Token> t, int open, int end)
    {
        int close = SqlTokenizer.SkipGroup(t, open, end);
        int query = open + 1;
        if (query < end && t[query].IsWord("XMLNAMESPACES"))
        {
            query = SqlTokenizer.SkipGroup(t, query + 1, end) + 1; // and its comma
        }

        if (close < 0 || query <= open || query >= close || t[query].Kind != TokenKind.Text)
        {
            return true;
        }

        for (int k = query; k < close; k++)
        {
            if (t[k].Kind == TokenKind.Text && OutsideXQuery().IsMatch(t[k].Value))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Any prefix, and blanks or a comment "(: :)" before the '('. "/doc/item" is a path, not a call.</summary>
    [GeneratedRegex(
        @"(?<![\w.\-])(?:collection|uri-collection|doc|doc-available|view|unparsed-text[\w\-]*)\s*\(|(?<![\w.\-])import(?:\s|\(:)",
        RegexOptions.CultureInvariant)]
    private static partial Regex OutsideXQuery();
}
