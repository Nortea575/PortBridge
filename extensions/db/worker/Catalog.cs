namespace PortBridge.Database;

internal static class Catalog
{
    public static string Tables(string engine) => engine switch
    {
        "sqlite" => """
            SELECT 'main', name, type FROM main.sqlite_schema
            WHERE type IN ('table','view') AND name NOT GLOB 'sqlite_*'
            ORDER BY name
            """,
        "mysql" => """
            SELECT TABLE_SCHEMA, TABLE_NAME, CASE WHEN TABLE_TYPE='VIEW' THEN 'view' ELSE 'table' END
            FROM information_schema.TABLES
            WHERE TABLE_SCHEMA=DATABASE() AND TABLE_TYPE IN ('BASE TABLE','VIEW')
            ORDER BY TABLE_NAME
            """,
        "postgres" => """
            SELECT table_schema, table_name, CASE WHEN table_type='VIEW' THEN 'view' ELSE 'table' END
            FROM information_schema.tables
            WHERE table_schema NOT IN ('information_schema','pg_catalog')
              AND table_schema !~ '^pg_(temp|toast)' AND table_type IN ('BASE TABLE','VIEW')
            ORDER BY table_schema, table_name
            """,
        "sqlserver" => """
            SELECT SCHEMA_NAME(schema_id), name, CASE WHEN type='V' THEN 'view' ELSE 'table' END
            FROM sys.objects WHERE type IN ('U','V') AND is_ms_shipped=0
            ORDER BY 1,2
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };

    // Read key, nullability, generated and binary flags from the server before every write.
    public static string Columns(string engine) => engine switch
    {
        "sqlite" => """
            SELECT c.name, c.type, c.pk>0 AND t.type='table', c."notnull"=0 AND c.pk=0,
                   c.hidden IN (2,3) OR (c.pk>0 AND upper(c.type)='INTEGER' AND
                       NOT EXISTS(SELECT 1 FROM pragma_index_list(@tbl, 'main') WHERE origin='pk')),
                   upper(c.type)='BLOB'
            FROM pragma_table_xinfo(@tbl, 'main') c JOIN main.sqlite_schema t ON t.name=@tbl
            WHERE @sch='main' AND t.type IN ('table','view') AND t.name NOT GLOB 'sqlite_*' AND c.hidden<>1
            ORDER BY c.cid
            """,
        "mysql" => """
            SELECT c.COLUMN_NAME, c.COLUMN_TYPE, c.COLUMN_KEY='PRI' AND t.TABLE_TYPE='BASE TABLE',
                   c.IS_NULLABLE='YES', c.EXTRA LIKE '%auto_increment%' OR c.EXTRA LIKE '%VIRTUAL GENERATED%'
                   OR c.EXTRA LIKE '%STORED GENERATED%',
                   c.DATA_TYPE IN ('binary','varbinary','tinyblob','blob','mediumblob','longblob','geometry')
            FROM information_schema.COLUMNS c JOIN information_schema.TABLES t
              ON t.TABLE_SCHEMA=c.TABLE_SCHEMA AND t.TABLE_NAME=c.TABLE_NAME
            WHERE c.TABLE_SCHEMA=DATABASE() AND BINARY c.TABLE_SCHEMA=BINARY @sch AND BINARY c.TABLE_NAME=BINARY @tbl
            ORDER BY c.ORDINAL_POSITION
            """,
        "postgres" => """
            SELECT a.attname, format_type(a.atttypid,a.atttypmod),
                   EXISTS (SELECT FROM pg_constraint k WHERE k.conrelid=t.oid AND k.contype='p'
                           AND a.attnum=ANY(k.conkey)),
                   NOT a.attnotnull, a.attidentity<>'' OR a.attgenerated<>'' OR
                       COALESCE(pg_get_expr(d.adbin,d.adrelid) LIKE 'nextval(%',false),
                   a.atttypid='bytea'::regtype
            FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class t ON a.attrelid=t.oid
            JOIN pg_catalog.pg_namespace s ON s.oid=t.relnamespace
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid=t.oid AND d.adnum=a.attnum
            WHERE s.nspname=@sch AND t.relname=@tbl AND a.attnum>0 AND NOT a.attisdropped
              AND t.relkind IN ('r','p','v') AND s.nspname NOT IN ('information_schema','pg_catalog')
              AND s.nspname !~ '^pg_(temp|toast)'
            ORDER BY a.attnum
            """,
        "sqlserver" => """
            SELECT c.name, TYPE_NAME(c.user_type_id),
                   CASE WHEN EXISTS (
                       SELECT 1 FROM sys.indexes i JOIN sys.index_columns k
                         ON k.object_id=i.object_id AND k.index_id=i.index_id
                       WHERE i.object_id=t.object_id AND i.is_primary_key=1
                         AND k.column_id=c.column_id AND k.key_ordinal>0) THEN 1 ELSE 0 END,
                   c.is_nullable, CASE WHEN c.is_identity=1 OR c.is_computed=1 OR c.generated_always_type<>0
                       OR c.system_type_id=189 THEN 1 ELSE 0 END,
                   CASE WHEN c.system_type_id IN (34,165,173,189) THEN 1 ELSE 0 END
            FROM sys.columns c JOIN sys.objects t ON t.object_id=c.object_id
            WHERE SCHEMA_NAME(t.schema_id)=@sch AND t.name=@tbl AND t.type IN ('U','V')
              AND t.is_ms_shipped=0 AND c.is_hidden=0
            ORDER BY c.column_id
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(engine))
    };
}
