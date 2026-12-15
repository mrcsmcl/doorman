namespace Doorman.SqlAnalysis;

/// <summary>
/// PostgreSQL functions a statement may call and still be classified by its own kind: built-ins (and a few common
/// extension functions) that only compute a value from their arguments or read session information. Anything else
/// (user functions, dblink, set_config, pg_terminate_backend, file and large-object functions, functions that run
/// SQL given as text such as query_to_xml...) makes the statement code. Names are lower-case, compared exactly.
/// </summary>
internal static class PostgreSqlFunctions
{
    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        // Aggregates and window functions
        "count", "sum", "avg", "min", "max", "array_agg", "string_agg", "json_agg", "jsonb_agg", "json_agg_strict",
        "jsonb_agg_strict", "json_object_agg", "jsonb_object_agg", "json_object_agg_strict", "jsonb_object_agg_strict",
        "json_object_agg_unique", "jsonb_object_agg_unique", "json_object_agg_unique_strict",
        "jsonb_object_agg_unique_strict", "bool_and", "bool_or", "every", "bit_and", "bit_or", "bit_xor", "stddev",
        "stddev_pop", "stddev_samp", "variance", "var_pop", "var_samp", "corr", "covar_pop", "covar_samp", "regr_avgx",
        "regr_avgy", "regr_count", "regr_intercept", "regr_r2", "regr_slope", "regr_sxx", "regr_sxy", "regr_syy",
        "mode", "percentile_cont", "percentile_disc", "range_agg", "range_intersect_agg", "any_value", "xmlagg",
        "row_number", "rank", "dense_rank", "percent_rank", "cume_dist", "ntile", "lag", "lead", "first_value",
        "last_value", "nth_value", "grouping", "rollup", "cube",

        // Conditional expressions and SQL keyword functions
        "coalesce", "nullif", "greatest", "least", "num_nonnulls", "num_nulls", "cast", "treat", "extract",
        "position", "substring", "overlay", "trim", "normalize", "overlaps", "merge_action",

        // Math
        "abs", "cbrt", "ceil", "ceiling", "degrees", "div", "exp", "factorial", "floor", "gcd", "lcm", "ln", "log",
        "log10", "min_scale", "mod", "pi", "power", "pow", "radians", "round", "scale", "sign", "sqrt", "trim_scale",
        "trunc", "width_bucket", "random", "random_normal", "acos", "acosd", "asin", "asind", "atan", "atand", "atan2",
        "atan2d", "cos", "cosd", "cot", "cotd", "sin", "sind", "tan", "tand", "sinh", "cosh", "tanh", "asinh", "acosh",
        "atanh", "erf", "erfc", "gamma", "lgamma",

        // Strings and binary strings
        "ascii", "bit_length", "btrim", "char_length", "character_length", "chr", "concat", "concat_ws", "format",
        "initcap", "left", "length", "lower", "lpad", "ltrim", "md5", "octet_length", "quote_ident", "quote_literal",
        "quote_nullable", "regexp_count", "regexp_instr", "regexp_like", "regexp_match", "regexp_matches",
        "regexp_replace", "regexp_split_to_array", "regexp_split_to_table", "regexp_substr", "repeat", "replace",
        "reverse", "right", "rpad", "rtrim", "split_part", "starts_with", "string_to_array", "string_to_table", "strpos",
        "substr", "to_ascii", "to_hex", "to_bin", "to_oct", "translate", "unistr", "upper", "casefold", "convert",
        "convert_from", "convert_to", "decode", "encode", "get_bit", "get_byte", "set_bit", "set_byte", "bit_count",
        "sha224", "sha256", "sha384", "sha512", "crc32", "crc32c", "parse_ident", "is_normalized",

        // Formatting
        "to_char", "to_date", "to_number", "to_timestamp",

        // Date and time
        "age", "clock_timestamp", "current_date", "current_time", "current_timestamp", "date_add", "date_bin",
        "date_part", "date_subtract", "date_trunc", "isfinite", "justify_days", "justify_hours", "justify_interval",
        "localtime", "localtimestamp", "make_date", "make_interval", "make_time", "make_timestamp", "make_timestamptz",
        "now", "statement_timestamp", "timeofday", "transaction_timestamp", "timezone",

        // Enums, geometry, network
        "enum_first", "enum_last", "enum_range", "area", "center", "diameter", "height", "isclosed", "isopen",
        "npoints", "pclose", "popen", "radius", "slope", "width", "box", "circle", "line", "lseg", "path", "point",
        "polygon", "bound_box", "abbrev", "broadcast", "family", "host", "hostmask", "inet_merge", "inet_same_family",
        "masklen", "netmask", "network", "set_masklen", "macaddr8_set7bit",

        // Text search (ts_stat and ts_rewrite are left out: they run a query given as text)
        "to_tsvector", "to_tsquery", "plainto_tsquery", "phraseto_tsquery", "websearch_to_tsquery", "ts_rank",
        "ts_rank_cd", "ts_headline", "setweight", "strip", "numnode", "querytree", "tsvector_to_array",
        "array_to_tsvector", "ts_delete", "ts_filter", "get_current_ts_config",

        // UUID
        "gen_random_uuid", "uuidv4", "uuidv7", "uuid_extract_timestamp", "uuid_extract_version",

        // JSON and XML
        "to_json", "to_jsonb", "array_to_json", "row_to_json", "json_build_array", "jsonb_build_array",
        "json_build_object", "jsonb_build_object", "json_object", "jsonb_object", "json_array_length",
        "jsonb_array_length", "json_each", "jsonb_each", "json_each_text", "jsonb_each_text", "json_extract_path",
        "jsonb_extract_path", "json_extract_path_text", "jsonb_extract_path_text", "json_object_keys",
        "jsonb_object_keys", "json_populate_record", "jsonb_populate_record", "jsonb_populate_record_valid",
        "json_populate_recordset", "jsonb_populate_recordset", "json_array_elements", "jsonb_array_elements",
        "json_array_elements_text", "jsonb_array_elements_text", "json_to_record", "jsonb_to_record",
        "json_to_recordset", "jsonb_to_recordset", "json_strip_nulls", "jsonb_strip_nulls", "jsonb_set",
        "jsonb_set_lax", "jsonb_insert", "jsonb_pretty", "json_typeof", "jsonb_typeof", "jsonb_path_exists",
        "jsonb_path_match", "jsonb_path_query", "jsonb_path_query_array", "jsonb_path_query_first",
        "jsonb_path_exists_tz", "jsonb_path_match_tz", "jsonb_path_query_tz", "jsonb_path_query_array_tz",
        "jsonb_path_query_first_tz", "json_scalar", "json_serialize", "json_array", "json_arrayagg", "json_objectagg",
        "json_exists", "json_query", "json_value", "json_table", "json", "xmlelement", "xmlforest", "xmlattributes",
        "xmlconcat", "xmlparse", "xmlpi", "xmlroot", "xmlserialize", "xmlexists", "xmltable", "xmlcomment", "xmltext",
        "xml_is_well_formed", "xml_is_well_formed_document", "xml_is_well_formed_content", "xpath", "xpath_exists",

        // Arrays, ranges, set-returning functions
        "array_append", "array_cat", "array_dims", "array_fill", "array_length", "array_lower", "array_ndims",
        "array_position", "array_positions", "array_prepend", "array_remove", "array_replace", "array_reverse",
        "array_sample", "array_shuffle", "array_sort", "array_to_string", "array_upper", "cardinality", "trim_array",
        "unnest", "generate_subscripts", "generate_series", "isempty", "lower_inc", "upper_inc", "lower_inf",
        "upper_inf", "range_merge", "multirange", "int4range", "int8range", "numrange", "tsrange", "tstzrange",
        "daterange", "int4multirange", "int8multirange", "nummultirange", "tsmultirange", "tstzmultirange",
        "datemultirange",

        // Sequences: nextval is refused by the server inside the read-only transaction of a read
        "nextval", "currval", "lastval",

        // Session and catalog information
        "current_user", "session_user", "current_role", "current_schema", "current_schemas", "current_database",
        "current_catalog", "current_setting", "version", "pg_backend_pid", "pg_typeof", "format_type",
        "col_description", "obj_description", "shobj_description", "has_table_privilege", "has_column_privilege",
        "has_any_column_privilege", "has_schema_privilege", "has_database_privilege", "has_function_privilege",
        "has_sequence_privilege", "pg_has_role", "row_security_active", "pg_table_is_visible", "pg_type_is_visible",
        "pg_function_is_visible", "to_regclass", "to_regtype", "to_regproc", "to_regprocedure", "to_regnamespace",
        "to_regrole", "pg_size_pretty", "pg_size_bytes", "pg_column_size", "pg_total_relation_size",
        "pg_relation_size", "pg_table_size", "pg_indexes_size", "pg_database_size", "pg_get_userbyid",
        "pg_encoding_to_char", "pg_client_encoding", "pg_is_in_recovery", "pg_postmaster_start_time",
        "inet_client_addr", "inet_client_port", "inet_server_addr", "inet_server_port",

        // Type names used as casts or with a modifier: varchar(10), numeric(10,2), timestamp(3)
        "int", "int2", "int4", "int8", "integer", "smallint", "bigint", "numeric", "decimal", "dec", "real", "float",
        "float4", "float8", "double", "precision", "varchar", "char", "character", "varying", "bpchar", "nchar",
        "national", "text", "name", "bool", "boolean", "bit", "varbit", "bytea", "date", "time", "timetz", "timestamp",
        "timestamptz", "interval", "second", "jsonb", "uuid", "xml", "inet", "cidr", "macaddr", "macaddr8", "money",
        "oid", "regclass", "regtype", "regproc", "regprocedure", "regnamespace", "regrole", "tsvector", "tsquery",

        // Tablesample methods
        "bernoulli", "system",

        // Common extensions that only compute values (unaccent, pg_trgm, fuzzystrmatch, pgcrypto, uuid-ossp)
        "unaccent", "similarity", "word_similarity", "strict_word_similarity", "levenshtein", "soundex",
        "difference", "metaphone", "digest", "uuid_generate_v4",
    };

    /// <summary>True for a function name (already normalized) that does not make the statement code.</summary>
    public static bool IsKnown(string name) => Known.Contains(name);
}
