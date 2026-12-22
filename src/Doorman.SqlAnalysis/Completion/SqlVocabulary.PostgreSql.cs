namespace Doorman.SqlAnalysis.Completion;

internal sealed partial class SqlVocabulary
{
    private static readonly SqlVocabulary PostgreSql = new(
        keywords: """
            SELECT INSERT UPDATE DELETE MERGE WITH FROM WHERE JOIN INNER LEFT RIGHT FULL OUTER CROSS NATURAL LATERAL ON USING AND
            OR NOT IN EXISTS BETWEEN LIKE ILIKE SIMILAR IS NULL TRUE FALSE GROUP ORDER BY HAVING ASC DESC NULLS FIRST LAST LIMIT
            OFFSET FETCH NEXT ROWS ROW ONLY DISTINCT ALL AS INTO VALUES SET UNION INTERSECT EXCEPT CASE WHEN THEN ELSE END
            RETURNING CONFLICT DO NOTHING EXCLUDED RECURSIVE MATERIALIZED OVER PARTITION WINDOW FILTER WITHIN MATCHED FOR SHARE
            SKIP LOCKED NOWAIT ANY SOME ARRAY ESCAPE CAST COLLATE INTERVAL DATE TIME TIMESTAMP EXPLAIN ANALYZE CREATE REPLACE
            ALTER DROP TRUNCATE TABLE VIEW INDEX UNIQUE CONCURRENTLY SEQUENCE SCHEMA FUNCTION PROCEDURE TRIGGER TYPE EXTENSION
            COLUMN ADD RENAME TO CONSTRAINT PRIMARY KEY FOREIGN REFERENCES CHECK DEFAULT CASCADE RESTRICT IF TEMPORARY TEMP
            UNLOGGED GENERATED ALWAYS IDENTITY COMMENT GRANT REVOKE CALL LANGUAGE RETURNS BEGIN DECLARE COMMIT ROLLBACK SAVEPOINT
            INTEGER BIGINT SMALLINT NUMERIC DECIMAL REAL DOUBLE PRECISION SERIAL BIGSERIAL VARCHAR CHAR TEXT BOOLEAN BYTEA UUID
            JSON JSONB TIMESTAMPTZ ROLLUP CUBE GROUPING SETS UNBOUNDED PRECEDING FOLLOWING CURRENT RANGE
            """,
        functions: """
            count sum avg min max coalesce nullif greatest least string_agg array_agg json_agg jsonb_agg json_build_object
            jsonb_build_object now current_date current_time current_timestamp localtimestamp clock_timestamp date_trunc
            date_part extract age make_date make_timestamp to_char to_date to_number to_timestamp concat concat_ws length lower
            upper initcap left right lpad rpad trim ltrim rtrim btrim substring substr position strpos replace translate
            reverse repeat split_part format md5 regexp_replace regexp_match regexp_matches regexp_split_to_table
            regexp_split_to_array string_to_array array_to_string array_length cardinality unnest generate_series
            generate_subscripts row_number rank dense_rank ntile lag lead first_value last_value nth_value percentile_cont
            percentile_disc abs ceil floor round trunc mod power sqrt sign exp ln log random gen_random_uuid nextval currval
            lastval setval to_json to_jsonb row_to_json jsonb_set jsonb_array_elements json_array_elements
            jsonb_array_elements_text jsonb_each jsonb_each_text jsonb_object_keys jsonb_extract_path_text jsonb_typeof
            jsonb_pretty bool_and bool_or every stddev variance cume_dist percent_rank pg_typeof version current_user
            current_schema current_database current_setting to_regclass pg_size_pretty pg_total_relation_size pg_relation_size
            """,
        reserved: """
            ALL ANALYSE ANALYZE AND ANY ARRAY AS ASC ASYMMETRIC AUTHORIZATION BINARY BOTH CASE CAST CHECK COLLATE COLLATION COLUMN
            CONCURRENTLY CONSTRAINT CREATE CROSS CURRENT_CATALOG CURRENT_DATE CURRENT_ROLE CURRENT_SCHEMA CURRENT_TIME
            CURRENT_TIMESTAMP CURRENT_USER DEFAULT DEFERRABLE DESC DISTINCT DO ELSE END EXCEPT FALSE FETCH FOR FOREIGN FREEZE
            FROM FULL GRANT GROUP HAVING ILIKE IN INITIALLY INNER INTERSECT INTO IS ISNULL JOIN LATERAL LEADING LEFT LIKE LIMIT
            LOCALTIME LOCALTIMESTAMP NATURAL NOT NOTNULL NULL OFFSET ON ONLY OR ORDER OUTER OVERLAPS PLACING PRIMARY REFERENCES
            RETURNING RIGHT SELECT SESSION_USER SIMILAR SOME SYMMETRIC SYSTEM_USER TABLE TABLESAMPLE THEN TO TRAILING TRUE UNION
            UNIQUE USER USING VARIADIC VERBOSE WHEN WHERE WINDOW WITH BETWEEN BIGINT BIT BOOLEAN CHAR CHARACTER COALESCE DEC
            DECIMAL EXISTS EXTRACT FLOAT GREATEST GROUPING INOUT INT INTEGER INTERVAL LEAST NATIONAL NCHAR NONE NORMALIZE NULLIF
            NUMERIC OUT OVERLAY POSITION PRECISION REAL ROW SETOF SMALLINT SUBSTRING TIME TIMESTAMP TREAT TRIM VALUES VARCHAR
            """,
        openQuote: '"',
        closeQuote: '"',
        nameQuotes: "\"",
        isPlainName: static name => name.Length > 0
            && (char.IsAsciiLetterLower(name[0]) || name[0] == '_')
            && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '_' or '$'));
}
