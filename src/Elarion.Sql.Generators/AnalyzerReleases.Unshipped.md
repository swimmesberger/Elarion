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
 ELSQL011 | Elarion.Sql | Error    | [SqlRecord] type declares a reserved member name (SqlMapper/Table/Select/ByKey/Set)
 ELSQL012 | Elarion.Sql | Warning  | Collection interpolated where SQL expects an array value (ANY/ALL, @>, <@, &&)
 ELSQL013 | Elarion.Sql | Error    | [SqlKey] property is nullable, stored as JSON or an array, flattened, or not mapped
 ELSQL014 | Elarion.Sql | Error    | [SqlVersion] on a record without a key, on more than one property, or on a key property
 ELSQL015 | Elarion.Sql | Error    | [SqlVersion] property is neither int nor long and not [SqlGenerated]
 ELSQL016 | Elarion.Sql | Error    | A converter does not convert the property's type, has an unsupported column type, or is declared twice
 ELSQL017 | Elarion.Sql | Error    | A column type or a type name only PostgreSQL has, without the PostgreSQL provider
 ELSQL018 | Elarion.Sql | Error    | [SqlEnum] on a property that is not an enum, or text storage for a [Flags] enum or property
 ELSQL019 | Elarion.Sql | Error    | A [SqlEmbedded] property cannot be flattened
 ELSQL020 | Elarion.Sql | Error    | A property carries mapping attributes that exclude each other
