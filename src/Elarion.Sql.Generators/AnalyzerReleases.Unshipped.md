### New Rules

 Rule ID  | Category    | Severity | Notes
----------|-------------|----------|---------------------------------------------------------------------------
 ELSQL001 | Elarion.Sql | Error    | Property type is not a supported SQL column type
 ELSQL002 | Elarion.Sql | Error    | Two properties map to the same column name
 ELSQL003 | Elarion.Sql | Error    | Required property is excluded from mapping
 ELSQL004 | Elarion.Sql | Error    | [SqlRecord] type has no mapped columns
 ELSQL005 | Elarion.Sql | Error    | [SqlRecord] type shape is unsupported (nested, generic, or abstract)
 ELSQL006 | Elarion.Sql | Error    | [SqlRecord] type has no usable constructor
 ELSQL007 | Elarion.Sql | Error    | Annotated property is not writable
 ELSQL010 | Elarion.Sql | Error    | [SqlRecord] type must be partial for self-mapping members
 ELSQL011 | Elarion.Sql | Error    | [SqlRecord] type declares a reserved member name (SqlMapper/Table/Select/SqlColumns/ByKey/ByKeys/Set/ForeignKeys/SortBy)
 ELSQL012 | Elarion.Sql | Warning  | Collection interpolated where SQL expects an array value (ANY/ALL, @>, <@, &&)
 ELSQL013 | Elarion.Sql | Error    | [SqlKey] property is nullable, stored as JSON or an array, flattened, or not mapped
 ELSQL014 | Elarion.Sql | Error    | [SqlVersion] on a record without a key, on more than one property, or on a key property
 ELSQL015 | Elarion.Sql | Error    | [SqlVersion] property is neither int nor long and not [SqlGenerated]
 ELSQL016 | Elarion.Sql | Error    | A converter does not convert the property's type, has an unsupported column type, or is declared twice
 ELSQL017 | Elarion.Sql | Error    | A column type or a type name only PostgreSQL has, without the PostgreSQL provider
 ELSQL018 | Elarion.Sql | Error    | [SqlEnum] on a property that is not an enum, or text storage for a [Flags] enum or property
 ELSQL019 | Elarion.Sql | Error    | A [SqlEmbedded] property cannot be flattened
 ELSQL020 | Elarion.Sql | Error    | A property carries mapping attributes that exclude each other
 ELSQL021 | Elarion.Sql | Error    | A record names a table, has a key or is from the schema, and the schema snapshot has no such table
 ELSQL022 | Elarion.Sql | Error    | A property maps a column its table does not have in the schema snapshot
 ELSQL023 | Elarion.Sql | Error    | A property's type does not match the type of its column in the schema snapshot
 ELSQL024 | Elarion.Sql | Error    | A property's nullability does not match its column in the schema snapshot
 ELSQL025 | Elarion.Sql | Error    | A record's key is neither the primary key nor a unique key of its table
 ELSQL026 | Elarion.Sql | Error    | An enum stored by name does not match the values its column allows or the labels of its enum type
 ELSQL027 | Elarion.Sql | Warning  | The schema snapshot is older than the migration scripts; the drift check is off
 ELSQL028 | Elarion.Sql | Warning  | The schema snapshot cannot be read; the drift check is off
 ELSQL029 | Elarion.Sql | Error    | A record from the schema has a column it cannot map or name
 ELSQL030 | Elarion.Sql | Warning  | A record from the schema has no readable snapshot, or a stale one without its table
 ELSQL031 | Elarion.Sql | Error    | [SqlArchive] on a record without a key, that maps archived_at or archived_by, or names its own table
 ELSQL032 | Elarion.Sql | Error    | The archive table of a record with [SqlArchive] is not in the schema snapshot
 ELSQL033 | Elarion.Sql | Error    | The archive table does not match its live table in the schema snapshot
 ELSQL034 | Elarion.Sql | Error    | A record with [SqlArchive] does not map a column of its table, which archiving would lose
 ELSQL035 | Elarion.Sql | Error    | [SqlForeignKey] references no keyed record of the project, or its columns do not match the parent's key
 ELSQL036 | Elarion.Sql | Error    | A foreign-key column's type differs from the parent's key column in the schema snapshot
 ELSQL037 | Elarion.Sql | Error    | The database the schema snapshot was written from refuses a described statement
 ELSQL038 | Elarion.Sql | Error    | A record's column is not in the result of the statement that reads it
 ELSQL039 | Elarion.Sql | Error    | A result column's type does not hold the type of the record's property
 ELSQL040 | Elarion.Sql | Error    | A result column can be NULL and the record's property cannot
 ELSQL041 | Elarion.Sql | Warning  | A fixed-text statement is not described in the schema snapshot
 ELSQL042 | Elarion.Sql | Warning  | SqlStatement.Verbatim or a hand-made SqlColumn<TRecord> gets text that is not a compile-time constant
 ELSQL043 | Elarion.Sql | Error    | A statement reads another module's read surface and the schema snapshot does not describe it
 ELSQL044 | Elarion.Sql | Error    | A record maps another module's read surface and has no readable schema snapshot
 ELSQL045 | Elarion.Sql | Warning  | The project reads another module's read surface without a schema snapshot
 ELSQL060 | Elarion.Sql | Error    | [SqlUnique] names no constraint, a type that is not a declared error, a constraint or error twice, more than six, or an error the row cannot build
 ELSQL061 | Elarion.Sql | Warning  | A constraint [SqlUnique] maps is not in the schema snapshot for the record's table
 ELSQL062 | Elarion.Sql | Error    | A constraint [SqlUnique] maps belongs to another table in the schema snapshot
 ELSQL063 | Elarion.Sql | Error    | A row record from a statement names no usable statement, or has a result column it cannot map or name
 ELSQL064 | Elarion.Sql | Warning  | A row record from a statement has no readable snapshot, a stale one, or one without the statement's description
 ELSQL065 | Elarion.Sql | Error    | A property without [SqlColumn] of a record whose columns come from the snapshot matches several columns alike
 ELSQL066 | Elarion.Sql | Error    | [SqlTenantScoped] names a column the record does not map, or one that is nullable, generated, the version, not a plain Guid, string, int or long, or flattened
 ELSQL067 | Elarion.Sql | Warning  | A unique constraint [SqlUnique] maps on a tenant-scoped record does not include the tenant column
 ELSQL068 | Elarion.Sql | Warning  | A fixed-text statement reads or writes the table of a tenant-scoped record and never names its tenant column
 ELSQL069 | Elarion.Sql | Error    | A declared query's placeholder names no parameter, or a parameter is named by no placeholder
 ELSQL070 | Elarion.Sql | Error    | The generator cannot write a declared query's method
 ELSQL071 | Elarion.Sql | Error    | A declared query numbers its own placeholders or holds more than one statement
 ELSQL072 | Elarion.Sql | Warning  | A declared query has more optional filters than are folded
 ELSQL073 | Elarion.Sql | Info     | A null test of a parameter is not an optional filter
 ELSQL074 | Elarion.Sql | Error    | A declared query's answer does not fit what its statement returns: rows, the rows changed (int), or nothing
 ELSQL075 | Elarion.Sql | Error    | A declared query's single value is read from a statement the snapshot describes with other than one result column
 ELSQL076 | Elarion.Sql | Error    | A declared query's answer cannot be read as a plain row type
 ELSQL077 | Elarion.Sql | Error    | A result column of a declared query is read into no member of its plain row type
 ELSQL078 | Elarion.Sql | Error    | A declared query's array parameter stands in an IN list, which takes one value per item
 ELSQL079 | Elarion.Sql | Warning  | A statement batch is created, or a declared query called, and neither run, returned nor passed on
 ELSQL080 | Elarion.Sql | Error    | [ResourceFilter] over a SQL record names a property, a method or a package the generator cannot use, or declares no rule
 ELSQL081 | Elarion.Sql | Error    | [SqlColumn(TypeName)] names vector or halfvec on a property that is no float[]
