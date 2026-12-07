-- Read-only database fingerprint: per-table row count and SHA-256 of all rows (ordered by primary key), keys,
-- foreign keys, check constraints, indexes and applied migrations. Writes only to a table variable.
SET NOCOUNT ON;
DECLARE @t TABLE (T sysname, N bigint, H varchar(64));
DECLARE @name nvarchar(300), @obj int, @ord nvarchar(max), @sql nvarchar(max), @n bigint, @h varbinary(32);
DECLARE c CURSOR LOCAL FAST_FORWARD FOR
  SELECT QUOTENAME(s.name)+'.'+QUOTENAME(t.name), t.object_id FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE t.is_ms_shipped=0;
OPEN c; FETCH NEXT FROM c INTO @name, @obj;
WHILE @@FETCH_STATUS = 0
BEGIN
  SELECT @ord = STRING_AGG(QUOTENAME(col.name), ',') WITHIN GROUP (ORDER BY ic.key_ordinal)
    FROM sys.indexes i JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id
    JOIN sys.columns col ON col.object_id=ic.object_id AND col.column_id=ic.column_id
    WHERE i.object_id=@obj AND i.is_primary_key=1;
  IF @ord IS NULL SELECT @ord = STRING_AGG(QUOTENAME(name), ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id=@obj AND system_type_id NOT IN (34,35,99,241);
  SET @sql = N'SELECT @n = COUNT_BIG(*) FROM ' + @name + N'; SELECT @h = HASHBYTES(''SHA2_256'', CAST((SELECT * FROM ' + @name + N' ORDER BY ' + @ord + N' FOR JSON PATH, INCLUDE_NULL_VALUES) AS nvarchar(max)));';
  EXEC sp_executesql @sql, N'@n bigint OUTPUT, @h varbinary(32) OUTPUT', @n OUTPUT, @h OUTPUT;
  INSERT @t VALUES (@name, @n, ISNULL(CONVERT(varchar(64), @h, 2), 'EMPTY'));
  SET @ord = NULL;
  FETCH NEXT FROM c INTO @name, @obj;
END
SELECT 'TBL ' + T + ' rows=' + CAST(N AS varchar(20)) + ' sha256=' + H FROM @t ORDER BY T;
SELECT 'KEY ' + OBJECT_NAME(k.parent_object_id) + '.' + k.name + ' ' + k.type COLLATE DATABASE_DEFAULT FROM sys.key_constraints k ORDER BY 1;
SELECT 'FK ' + OBJECT_NAME(f.parent_object_id) + '.' + f.name + ' -> ' + OBJECT_NAME(f.referenced_object_id) + ' ' + f.delete_referential_action_desc COLLATE DATABASE_DEFAULT + CASE WHEN f.is_not_trusted=1 OR f.is_disabled=1 THEN ' UNTRUSTED' ELSE '' END FROM sys.foreign_keys f ORDER BY 1;
SELECT 'CK ' + OBJECT_NAME(parent_object_id) + '.' + name FROM sys.check_constraints ORDER BY 1;
SELECT 'IX ' + OBJECT_NAME(object_id) + '.' + name FROM sys.indexes WHERE name IS NOT NULL AND OBJECTPROPERTY(object_id,'IsMsShipped')=0 ORDER BY 1;
SELECT 'MIG ' + MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId;
