namespace Doorman.SqlAnalysis;

/// <summary>
/// MySQL and MariaDB functions a statement may call and still be classified by its own kind: built-ins that only compute
/// a value from their arguments or read session information. Anything else is code: stored functions, loadable functions
/// and the built-ins that read files (LOAD_FILE), wait (SLEEP, BENCHMARK, MASTER_POS_WAIT...) or lock (GET_LOCK...).
/// </summary>
internal static class MySqlFunctions
{
    /// <summary>
    /// Built-ins the server recognizes only with '(' right after the name (without IGNORE_SPACE, which the provider's
    /// sql_mode leaves off): "COUNT (x)" calls a stored function named COUNT.
    /// </summary>
    private static readonly HashSet<string> Adjacent = new(StringComparer.Ordinal)
    {
        "ADDDATE", "BIT_AND", "BIT_OR", "BIT_XOR", "CAST", "COUNT", "CURDATE", "CURTIME", "DATE_ADD", "DATE_SUB", "EXTRACT",
        "GROUP_CONCAT", "JSON_ARRAYAGG", "JSON_OBJECTAGG", "MAX", "MID", "MIN", "NOW", "POSITION", "SESSION_USER", "STD",
        "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "SUBDATE", "SUBSTR", "SUBSTRING", "SUM", "SYSDATE", "SYSTEM_USER", "TRIM",
        "VARIANCE", "VAR_POP", "VAR_SAMP",
    };

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        // Aggregates and window functions
        "COUNT", "SUM", "AVG", "MIN", "MAX", "GROUP_CONCAT", "JSON_ARRAYAGG", "JSON_OBJECTAGG", "BIT_AND", "BIT_OR",
        "BIT_XOR", "STD", "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP", "ANY_VALUE", "GROUPING",
        "ROW_NUMBER", "RANK", "DENSE_RANK", "PERCENT_RANK", "CUME_DIST", "NTILE", "LAG", "LEAD", "FIRST_VALUE",
        "LAST_VALUE", "NTH_VALUE",

        // Conditional expressions, casts and keywords that are functions
        "IF", "IFNULL", "NULLIF", "ISNULL", "COALESCE", "GREATEST", "LEAST", "INTERVAL", "CAST", "CONVERT", "BINARY",
        "VALUES", "DEFAULT", "MATCH",

        // Math
        "ABS", "ACOS", "ASIN", "ATAN", "ATAN2", "CEIL", "CEILING", "CONV", "COS", "COT", "CRC32", "DEGREES", "EXP", "FLOOR",
        "LN", "LOG", "LOG10", "LOG2", "MOD", "PI", "POW", "POWER", "RADIANS", "RAND", "ROUND", "SIGN", "SIN", "SQRT", "TAN",
        "TRUNCATE", "BIT_COUNT",

        // Strings
        "ASCII", "BIN", "BIT_LENGTH", "CHAR", "CHAR_LENGTH", "CHARACTER_LENGTH", "CONCAT", "CONCAT_WS", "ELT", "EXPORT_SET",
        "FIELD", "FIND_IN_SET", "FORMAT", "FROM_BASE64", "HEX", "INSERT", "INSTR", "LCASE", "LEFT", "LENGTH", "LOCATE",
        "LOWER", "LPAD", "LTRIM", "MAKE_SET", "MID", "OCT", "OCTET_LENGTH", "ORD", "POSITION", "QUOTE", "REGEXP_INSTR",
        "REGEXP_LIKE", "REGEXP_REPLACE", "REGEXP_SUBSTR", "REPEAT", "REPLACE", "REVERSE", "RIGHT", "RPAD", "RTRIM",
        "SOUNDEX", "SPACE", "STRCMP", "SUBSTR", "SUBSTRING", "SUBSTRING_INDEX", "TO_BASE64", "TRIM", "UCASE", "UNHEX",
        "UPPER", "WEIGHT_STRING", "MD5", "SHA", "SHA1", "SHA2", "COMPRESS", "UNCOMPRESS", "UNCOMPRESSED_LENGTH",
        "AES_ENCRYPT", "AES_DECRYPT", "RANDOM_BYTES", "CHARSET", "COLLATION", "COERCIBILITY",

        // Date and time
        "ADDDATE", "ADDTIME", "CONVERT_TZ", "CURDATE", "CURRENT_DATE", "CURRENT_TIME", "CURRENT_TIMESTAMP", "CURTIME", "DATE",
        "DATEDIFF", "DATE_ADD", "DATE_FORMAT", "DATE_SUB", "DAY", "DAYNAME", "DAYOFMONTH", "DAYOFWEEK", "DAYOFYEAR", "EXTRACT",
        "FROM_DAYS", "FROM_UNIXTIME", "GET_FORMAT", "HOUR", "LAST_DAY", "LOCALTIME", "LOCALTIMESTAMP", "MAKEDATE", "MAKETIME",
        "MICROSECOND", "MINUTE", "MONTH", "MONTHNAME", "NOW", "PERIOD_ADD", "PERIOD_DIFF", "QUARTER", "SECOND", "SEC_TO_TIME",
        "STR_TO_DATE", "SUBDATE", "SUBTIME", "SYSDATE", "TIME", "TIMEDIFF", "TIMESTAMP", "TIMESTAMPADD", "TIMESTAMPDIFF",
        "TIME_FORMAT", "TIME_TO_SEC", "TO_DAYS", "TO_SECONDS", "UNIX_TIMESTAMP", "UTC_DATE", "UTC_TIME", "UTC_TIMESTAMP",
        "WEEK", "WEEKDAY", "WEEKOFYEAR", "YEAR", "YEARWEEK",

        // JSON and XML
        "JSON_ARRAY", "JSON_ARRAY_APPEND", "JSON_ARRAY_INSERT", "JSON_CONTAINS", "JSON_CONTAINS_PATH", "JSON_DEPTH",
        "JSON_EXTRACT", "JSON_INSERT", "JSON_KEYS", "JSON_LENGTH", "JSON_MERGE", "JSON_MERGE_PATCH", "JSON_MERGE_PRESERVE",
        "JSON_OBJECT", "JSON_OVERLAPS", "JSON_PRETTY", "JSON_QUOTE", "JSON_REMOVE", "JSON_REPLACE", "JSON_SCHEMA_VALID",
        "JSON_SEARCH", "JSON_SET", "JSON_STORAGE_SIZE", "JSON_TABLE", "JSON_TYPE", "JSON_UNQUOTE", "JSON_VALID", "JSON_VALUE",
        "EXTRACTVALUE", "UPDATEXML",

        // Network and UUID
        "INET_ATON", "INET_NTOA", "INET6_ATON", "INET6_NTOA", "IS_IPV4", "IS_IPV4_COMPAT", "IS_IPV4_MAPPED", "IS_IPV6", "UUID",
        "UUID_SHORT", "UUID_TO_BIN", "BIN_TO_UUID", "IS_UUID",

        // Spatial functions that only compute
        "POINT", "LINESTRING", "POLYGON", "ST_ASTEXT", "ST_ASWKT", "ST_ASGEOJSON", "ST_ASBINARY", "ST_AREA", "ST_CONTAINS",
        "ST_DISTANCE", "ST_DISTANCE_SPHERE", "ST_GEOMFROMTEXT", "ST_GEOMETRYTYPE", "ST_INTERSECTS", "ST_LATITUDE", "ST_LENGTH",
        "ST_LONGITUDE", "ST_SRID", "ST_WITHIN", "ST_X", "ST_Y",

        // Session information
        "CONNECTION_ID", "CURRENT_ROLE", "CURRENT_USER", "DATABASE", "FOUND_ROWS", "LAST_INSERT_ID", "ROW_COUNT", "SCHEMA",
        "SESSION_USER", "SYSTEM_USER", "USER", "VERSION", "FORMAT_BYTES",

        // Reserved type names, which take a length: CONVERT(x, DECIMAL(10, 2))
        "DECIMAL", "NUMERIC", "FLOAT", "DOUBLE", "REAL", "VARCHAR", "VARBINARY", "TINYINT", "SMALLINT", "MEDIUMINT", "INT",
        "INTEGER", "BIGINT",
    };

    private static readonly HashSet<string> Locking = new(StringComparer.Ordinal)
    {
        "GET_LOCK", "RELEASE_LOCK", "RELEASE_ALL_LOCKS", "IS_FREE_LOCK", "IS_USED_LOCK",
    };

    /// <summary>
    /// True for a call that does not make the statement code. <paramref name="upper"/> is an unquoted, unqualified name in
    /// upper case; <paramref name="adjacent"/> tells that '(' comes right after it.
    /// </summary>
    public static bool IsKnown(string upper, bool adjacent) => Known.Contains(upper) && (adjacent || !Adjacent.Contains(upper));

    /// <summary>User-level lock functions: row locking as well as code.</summary>
    public static bool IsLocking(string upper) => Locking.Contains(upper);
}
