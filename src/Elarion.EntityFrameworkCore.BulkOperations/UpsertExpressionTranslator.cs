using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Elarion.EntityFrameworkCore.BulkOperations;

/// <summary>
/// Translates the <c>(stored, incoming) =&gt; …</c> lambdas of an upsert (a <c>SetProperty</c> value, a
/// <c>Where</c> condition) into a <see cref="BulkSqlFragment"/> for <c>ON CONFLICT … DO UPDATE</c> (FR-019 to
/// FR-021). Deliberately not EF Core's query translator: binding these lambdas to it needs provider-facing
/// internals for a grammar of a dozen nodes.
/// </summary>
/// <remarks>
/// <para>
/// A property of the first parameter is the stored row's column, qualified by the target table's own delimited
/// name (the statement does not alias the target, so an index filter that names the table still applies); of the
/// second, <c>EXCLUDED."column"</c>. In <c>DO UPDATE</c> only these two relations are visible, so neither the
/// arrays' <c>unnest</c> alias nor the staging table can capture a column. A constant or captured value is read
/// once and becomes a parameter, typed by the mapping of the property it meets (and so sent through its value
/// converter), else by the type mapping source; a null becomes <c>NULL</c>.
/// </para>
/// <para>
/// Nulls follow C#, not SQL's three-valued logic: <c>==</c> and <c>!=</c> are <c>IS [NOT] DISTINCT FROM</c>, an
/// ordered comparison with a null operand is false (<c>(a &lt; b) IS TRUE</c>), and a <see cref="bool"/> that the
/// database could hold as null counts as false where C# needs a <see cref="bool"/> (<c>&amp;&amp;</c>, <c>||</c>,
/// <c>!</c>, the test of <c>?:</c>). Lifted operators keep C#'s nulls: <c>null + 1</c> is null, <c>!(bool?)null</c>
/// is null. <c>Value</c> of a null does not throw; the null flows on.
/// </para>
/// </remarks>
internal sealed class UpsertExpressionTranslator {
    private const string Grammar =
        "a value or condition may use the mapped scalar properties of both rows (members of complex properties " +
        "included), constants and captured variables, + - * / and unary minus on numbers, == != < <= > >=, " +
        "&& || !, ??, ?:, a comparison with null, and HasValue and Value of a nullable value";

    private readonly BulkInsertTarget _target;
    private readonly ISqlGenerationHelper _sqlHelper;
    private readonly IRelationalTypeMappingSource _mappingSource;
    private readonly string _table;

    public UpsertExpressionTranslator(
        BulkInsertTarget target,
        ISqlGenerationHelper sqlHelper,
        IRelationalTypeMappingSource mappingSource) {
        _target = target;
        _sqlHelper = sqlHelper;
        _mappingSource = mappingSource;
        _table = sqlHelper.DelimitIdentifier(target.StoreObject.Name, target.StoreObject.Schema);
    }

    /// <summary>Translates the value of <c>SetProperty(property, (stored, incoming) =&gt; value)</c>.</summary>
    public BulkSqlFragment TranslateValue(LambdaExpression value, IProperty assigned, string method) {
        var translation = new Translation(this, value, method);
        return Build(translation.Translate(value.Body, assigned.GetRelationalTypeMapping()));
    }

    /// <summary>Translates the condition of <c>Where((stored, incoming) =&gt; condition)</c>.</summary>
    /// <remarks>A null result needs no coercion here: <c>WHERE</c> treats it as false, which is C#'s answer.</remarks>
    public BulkSqlFragment TranslateCondition(LambdaExpression condition, string method) {
        var translation = new Translation(this, condition, method);
        return Build(translation.Translate(condition.Body, null));
    }

    private static BulkSqlFragment Build(Sql sql) {
        var builder = new BulkSqlFragment.Builder();
        foreach (var part in sql.Parts)
            if (part is BulkParameter parameter) builder.Append(parameter);
            else builder.Append((string)part);
        return builder.Build();
    }

    /// <summary>SQL as text and parameter slots, and whether the database can answer null for it.</summary>
    private sealed record Sql(IReadOnlyList<object> Parts, bool CanBeNull) {
        public static Sql Text(string text, bool canBeNull) {
            return new Sql([text], canBeNull);
        }

        // Concatenates strings and translated pieces; every composite is parenthesized by its caller's text, so
        // embedding needs no precedence rules.
        public static Sql Of(bool canBeNull, params object[] items) {
            var parts = new List<object>();
            foreach (var item in items)
                if (item is Sql sql) parts.AddRange(sql.Parts);
                else parts.Add(item);
            return new Sql(parts, canBeNull);
        }
    }

    /// <summary>One lambda's translation: its two parameters, and the call that passed it, for messages.</summary>
    private sealed class Translation(UpsertExpressionTranslator owner, LambdaExpression lambda, string method) {
        private readonly ParameterExpression _stored = lambda.Parameters[0];
        private readonly ParameterExpression _incoming = lambda.Parameters[1];

        private string Entity => owner._target.EntityType.DisplayName();

        public Sql Translate(Expression node, RelationalTypeMapping? expected) {
            switch (node) {
                case ConstantExpression constant:
                    return Value(constant.Value, constant.Type, expected);

                case MemberExpression member when RootParameter(member) is not null:
                    return Member(member);

                case MemberExpression member:
                    return Value(Evaluate(member), member.Type, expected);

                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                    return Convert(convert, expected);

                case UnaryExpression { NodeType: ExpressionType.Not } not:
                    return Not(not);

                case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negate:
                    EnsureArithmetic(negate, negate.Method, negate.Operand);
                    var operand = Translate(negate.Operand, expected);
                    return Sql.Of(operand.CanBeNull, "(- ", operand, ")");

                case BinaryExpression binary:
                    return Binary(binary, expected);

                case ConditionalExpression conditional: {
                    var test = Condition(Translate(conditional.Test, null));
                    var ifTrue = Translate(conditional.IfTrue, ExpectedFor(conditional.IfTrue, conditional.IfFalse, expected));
                    var ifFalse = Translate(conditional.IfFalse, ExpectedFor(conditional.IfFalse, conditional.IfTrue, expected));
                    return Sql.Of(ifTrue.CanBeNull || ifFalse.CanBeNull,
                        "CASE WHEN ", test, " THEN ", ifTrue, " ELSE ", ifFalse, " END");
                }

                case MethodCallExpression:
                    throw Refused(node, "it calls a method, which has no translation");

                case ParameterExpression:
                    throw Refused(node, "it uses a row as a whole; name a property of it");

                default:
                    throw Refused(node, $"a {node.NodeType} expression has no translation");
            }
        }

        private Sql Binary(BinaryExpression binary, RelationalTypeMapping? expected) {
            switch (binary.NodeType) {
                case ExpressionType.Add or ExpressionType.AddChecked or ExpressionType.Subtract
                    or ExpressionType.SubtractChecked or ExpressionType.Multiply or ExpressionType.MultiplyChecked
                    or ExpressionType.Divide: {
                    if (binary.Method?.DeclaringType == typeof(string))
                        throw Refused(binary, "it concatenates strings, which has no translation");
                    EnsureArithmetic(binary, binary.Method, binary.Left, binary.Right);
                    var (left, right) = Operands(binary.Left, binary.Right, expected);
                    var op = binary.NodeType switch {
                        ExpressionType.Add or ExpressionType.AddChecked => " + ",
                        ExpressionType.Subtract or ExpressionType.SubtractChecked => " - ",
                        ExpressionType.Multiply or ExpressionType.MultiplyChecked => " * ",
                        _ => " / "
                    };
                    return Sql.Of(left.CanBeNull || right.CanBeNull, "(", left, op, right, ")");
                }

                case ExpressionType.Equal or ExpressionType.NotEqual: {
                    var equal = binary.NodeType == ExpressionType.Equal;
                    var (leftNode, rightNode) = UnwrapEnums(binary.Left, binary.Right);
                    leftNode = Captured(leftNode);
                    rightNode = Captured(rightNode);
                    if (IsNull(leftNode) || IsNull(rightNode)) {
                        var other = Translate(IsNull(leftNode) ? rightNode : leftNode, null);
                        return Sql.Of(false, "(", other, equal ? " IS NULL)" : " IS NOT NULL)");
                    }

                    var (left, right) = Operands(leftNode, rightNode, null);
                    return Sql.Of(false, "(", left, equal ? " IS NOT DISTINCT FROM " : " IS DISTINCT FROM ", right, ")");
                }

                case ExpressionType.LessThan or ExpressionType.LessThanOrEqual or ExpressionType.GreaterThan
                    or ExpressionType.GreaterThanOrEqual: {
                    if (binary.Method is { } method && !OrderedTypes.Contains(method.DeclaringType!))
                        throw Refused(binary, $"it orders by the operator of '{method.DeclaringType!.Name}', whose " +
                                              "order the database need not share");
                    var (leftNode, rightNode) = UnwrapEnums(binary.Left, binary.Right);
                    EnsureOrderPreserved(binary, leftNode);
                    EnsureOrderPreserved(binary, rightNode);
                    var (left, right) = Operands(leftNode, rightNode, null);
                    var op = binary.NodeType switch {
                        ExpressionType.LessThan => " < ",
                        ExpressionType.LessThanOrEqual => " <= ",
                        ExpressionType.GreaterThan => " > ",
                        _ => " >= "
                    };
                    // C#'s lifted comparison is false when an operand is null; SQL's is null, which NOT keeps null.
                    return left.CanBeNull || right.CanBeNull
                        ? Sql.Of(false, "((", left, op, right, ") IS TRUE)")
                        : Sql.Of(false, "(", left, op, right, ")");
                }

                case ExpressionType.AndAlso or ExpressionType.OrElse: {
                    if (binary.Method is not null)
                        throw Refused(binary, "it uses a user-defined operator, which has no translation");
                    var left = Condition(Translate(binary.Left, null));
                    var right = Condition(Translate(binary.Right, null));
                    return Sql.Of(false, "(", left, binary.NodeType == ExpressionType.AndAlso ? " AND " : " OR ", right, ")");
                }

                case ExpressionType.Coalesce: {
                    if (binary.Conversion is not null)
                        throw Refused(binary, "it converts the left operand, which has no translation");
                    var (left, right) = Operands(binary.Left, binary.Right, expected);
                    return Sql.Of(right.CanBeNull, "COALESCE(", left, ", ", right, ")");
                }

                default:
                    throw Refused(binary, $"the operator {binary.NodeType} has no translation");
            }
        }

        // Each operand of a binary node is translated with the mapping of the other one, so a constant compared
        // with or added to a property takes that property's mapping and converter.
        private (Sql Left, Sql Right) Operands(Expression left, Expression right, RelationalTypeMapping? expected) {
            return (Translate(left, ExpectedFor(left, right, expected)), Translate(right, ExpectedFor(right, left, expected)));
        }

        private RelationalTypeMapping? ExpectedFor(Expression self, Expression other, RelationalTypeMapping? parent) {
            if (InferMapping(other) is { } mapping && Fits(mapping, self.Type)) return mapping;
            return parent is not null && Fits(parent, self.Type) ? parent : null;
        }

        private Sql Not(UnaryExpression not) {
            if (not.Method is not null || Strip(not.Type) != typeof(bool))
                throw Refused(not, "only a bool can be negated; bitwise operators have no translation");

            var operand = Translate(not.Operand, null);
            // !(bool?)null is null in C#, as NOT NULL is in SQL; a bool that the database holds as null is false.
            return Nullable.GetUnderlyingType(not.Type) is not null
                ? Sql.Of(operand.CanBeNull, "(NOT ", operand, ")")
                : Sql.Of(false, "(NOT ", Condition(operand), ")");
        }

        private static Sql Condition(Sql sql) {
            return sql.CanBeNull ? Sql.Of(false, "(", sql, " IS TRUE)") : sql;
        }

        private Sql Convert(UnaryExpression convert, RelationalTypeMapping? expected) {
            if (IsCapturedValue(convert)) return Value(Evaluate(convert), convert.Type, expected);

            var from = convert.Operand.Type;
            var to = convert.Type;
            // T to T?, and back (an explicit cast reads Value): the SQL is the same.
            if (Strip(from) == Strip(to)) return Translate(convert.Operand, expected);

            if (IsWidening(Strip(from), Strip(to))) {
                if (InferMapping(convert.Operand) is { Converter: not null })
                    throw Refused(convert, "it converts a property with a value converter, whose stored value is no number");
                var operand = Translate(convert.Operand, null);
                var storeType = owner.MappingFor(Strip(to), convert).StoreType;
                return Sql.Of(operand.CanBeNull, "CAST(", operand, " AS " + storeType + ")");
            }

            throw Refused(convert, $"the conversion from '{from.Name}' to '{to.Name}' has no translation; only " +
                                   "widening numeric conversions and nullable wrapping translate");
        }

        // `Convert(e.Status, Int32) == 1`: the compiler compares enums by their underlying value, and folds an enum
        // literal into a number. Both sides go back to the enum, so a constant meets the property's own mapping and
        // its converter (an enum stored as text compares by name).
        private (Expression Left, Expression Right) UnwrapEnums(Expression left, Expression right) {
            var leftEnum = EnumOperand(left);
            var rightEnum = EnumOperand(right);
            if (leftEnum is null && rightEnum is null) return (left, right);

            var enumType = Strip((leftEnum ?? rightEnum)!.Type);
            return (leftEnum ?? AsEnum(left, enumType), rightEnum ?? AsEnum(right, enumType));

            Expression AsEnum(Expression side, Type enumType) {
                if (!IsCapturedValue(side) || Strip(side.Type) != Enum.GetUnderlyingType(enumType)) return side;
                var value = Evaluate(side);
                return Expression.Constant(value is null ? null : Enum.ToObject(enumType, value),
                    Nullable.GetUnderlyingType(side.Type) is not null ? typeof(Nullable<>).MakeGenericType(enumType) : enumType);
            }
        }

        private static Expression? EnumOperand(Expression side) {
            return side is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
                   && Strip(convert.Operand.Type) is { IsEnum: true } enumType
                   && Enum.GetUnderlyingType(enumType) == Strip(convert.Type)
                ? convert.Operand
                : null;
        }

        // A captured side is read once, here, and from then on is a constant.
        private Expression Captured(Expression side) {
            return side is ConstantExpression || !IsCapturedValue(side) ? side : Expression.Constant(Evaluate(side), side.Type);
        }

        // A value the call reads once: a constant, a member chain that does not start at a row, and conversions of
        // these. Anything else without a row in it (captured arithmetic, say) is translated node by node.
        private bool IsCapturedValue(Expression expression) {
            return expression switch {
                ConstantExpression => true,
                MemberExpression member => RootParameter(member) is null && !References(member),
                UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert =>
                    IsCapturedValue(convert.Operand),
                _ => false
            };
        }

        private static bool IsNull(Expression side) {
            return side is ConstantExpression { Value: null };
        }

        private Sql Value(object? value, Type type, RelationalTypeMapping? expected) {
            if (value is null) return Sql.Text("NULL", true);

            var mapping = expected is not null && Fits(expected, type) ? expected : owner.MappingFor(Strip(type), null);
            return new Sql([new BulkParameter(mapping, value)], false);
        }

        private Sql Member(MemberExpression member) {
            if (Nullable.GetUnderlyingType(member.Expression!.Type) is not null) {
                var operand = Translate(member.Expression, null);
                return member.Member.Name == nameof(Nullable<int>.HasValue)
                    ? Sql.Of(false, "(", operand, " IS NOT NULL)")
                    : operand;
            }

            var (column, isIncoming) = ResolveColumn(member);
            var name = owner._sqlHelper.DelimitIdentifier(column.ColumnName);
            return Sql.Text((isIncoming ? "EXCLUDED." : owner._table + ".") + name, column.CanBeNull);
        }

        private (ColumnReference Column, bool IsIncoming) ResolveColumn(MemberExpression member) {
            var chain = new Stack<MemberExpression>();
            Expression? node = member;
            while (node is MemberExpression access) {
                chain.Push(access);
                node = access.Expression;
            }

            if (node != _stored && node != _incoming) throw Refused(member, "it converts a row; name a property of it");

            var isIncoming = node == _incoming;
            var target = owner._target;
            ITypeBase type = target.EntityType;
            while (chain.Count > 0) {
                var access = chain.Pop();
                var name = access.Member.Name;
                if (chain.Count > 0) {
                    if (type.FindComplexProperty(name) is { } complex) {
                        type = complex.ComplexType;
                        continue;
                    }

                    throw NotScalar(member, type, name);
                }

                if (type.FindProperty(name) is not { } property) throw NotScalar(access, type, name);

                var columnName = property.GetColumnName(target.StoreObject)
                                 ?? throw Refused(access, $"'{property.Name}' is not mapped to a column of " +
                                                          $"'{target.StoreObject.DisplayName()}'");
                if (isIncoming && target.Columns.All(c => c.Property != property))
                    throw Refused(access, $"the insert does not write '{property.Name}' (the database generates it), " +
                                          "so the incoming row does not carry it; read it from the stored row");
                return (new ColumnReference(columnName, property.IsColumnNullable(target.StoreObject),
                    property.GetRelationalTypeMapping()), isIncoming);
            }

            throw Refused(member, "it names no property");
        }

        private NotSupportedException NotScalar(MemberExpression access, ITypeBase type, string name) {
            if (type is IEntityType entityType && (entityType.FindNavigation(name) is not null ||
                                                   entityType.FindSkipNavigation(name) is not null))
                return Refused(access, $"'{name}' is a navigation; only the row's own columns translate");
            if (type.FindComplexProperty(name) is not null)
                return Refused(access, $"'{name}' is a complex property as a whole; name its properties");
            if (type.FindProperty(name) is not null)
                return Refused(access, $"it reads a member of the property '{name}', which has no translation");
            return Refused(access, $"'{name}' is not a mapped property of '{type.DisplayName()}'");
        }

        private ParameterExpression? RootParameter(Expression expression) {
            var node = expression;
            while (true)
                switch (node) {
                    case MemberExpression { Expression: { } inner }:
                        node = inner;
                        continue;
                    case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                        node = convert.Operand;
                        continue;
                    case ParameterExpression parameter when parameter == _stored || parameter == _incoming:
                        return parameter;
                    default:
                        return null;
                }
        }

        private bool References(Expression expression) {
            var finder = new ParameterFinder(_stored, _incoming);
            finder.Visit(expression);
            return finder.Found;
        }

        // A captured value: a constant, a field (of a closure, of a captured struct, or static), HasValue and Value
        // of a captured nullable, and the compiler's implicit conversions of these. A property getter or a method
        // runs code at an unstated time, so it is refused; the caller reads it into a local first.
        private object? Evaluate(Expression expression) {
            switch (expression) {
                case ConstantExpression constant:
                    return constant.Value;

                case MemberExpression { Member: FieldInfo field } member: {
                    var instance = member.Expression is null ? null : Evaluate(member.Expression);
                    if (member.Expression is not null && instance is null)
                        throw Refused(member, "it reads a field of a captured null");
                    return field.GetValue(instance);
                }

                case MemberExpression { Member: PropertyInfo property } member
                    when Nullable.GetUnderlyingType(property.DeclaringType!) is not null: {
                    var instance = Evaluate(member.Expression!);
                    return property.Name == nameof(Nullable<int>.HasValue) ? instance is not null : instance;
                }

                case MemberExpression member:
                    throw Refused(member, $"it reads the property '{member.Member.Name}', which runs code; read it into " +
                                          "a local variable before the call");

                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert: {
                    var value = Evaluate(convert.Operand);
                    if (value is null) return null;

                    var from = Strip(convert.Operand.Type);
                    var to = Strip(convert.Type);
                    if (from == to) return value;
                    if (from.IsEnum && Enum.GetUnderlyingType(from) == to)
                        return System.Convert.ChangeType(value, to, CultureInfo.InvariantCulture);
                    if (IsWidening(from, to)) return System.Convert.ChangeType(value, to, CultureInfo.InvariantCulture);
                    throw Refused(convert, $"the conversion from '{from.Name}' to '{to.Name}' has no translation");
                }

                case MethodCallExpression:
                    throw Refused(expression, "it calls a method, which has no translation; compute the value into a " +
                                              "local variable before the call");

                default:
                    throw Refused(expression, $"a {expression.NodeType} expression has no translation");
            }
        }

        private void EnsureArithmetic(Expression node, MethodInfo? method, params Expression[] operands) {
            var type = Strip(node.Type);
            if (!NumericTypes.Contains(type) || (method is not null && method.DeclaringType != typeof(decimal)))
                throw Refused(node, $"arithmetic on '{type.Name}' has no translation; only numbers translate");
            foreach (var operand in operands)
                if (InferMapping(operand) is { Converter: not null })
                    throw Refused(node, $"'{operand}' has a value converter, so the database holds another value " +
                                        "than the property; arithmetic on it has no translation");
        }

        private void EnsureOrderPreserved(Expression node, Expression operand) {
            if (InferMapping(operand) is { Converter: { } converter }
                && !(converter.GetType().IsGenericType &&
                     converter.GetType().GetGenericTypeDefinition() == typeof(EnumToNumberConverter<,>)))
                throw Refused(node, $"'{operand}' has a value converter, so the database orders the stored values, " +
                                    "which need not order as the property's values do");
        }

        // The mapping a node carries, if any: a property's own, or the type mapping of a widening conversion.
        private RelationalTypeMapping? InferMapping(Expression node) {
            switch (node) {
                case UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert:
                    if (Strip(convert.Operand.Type) == Strip(convert.Type)) return InferMapping(convert.Operand);
                    return EnumOperand(convert) is not null || !References(convert.Operand)
                        ? null
                        : owner._mappingSource.FindMapping(Strip(convert.Type));
                case MemberExpression member when RootParameter(member) is not null:
                    if (Nullable.GetUnderlyingType(member.Expression!.Type) is not null)
                        return member.Member.Name == nameof(Nullable<int>.Value) ? InferMapping(member.Expression) : null;
                    return TryResolveMapping(member);
                case UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negate:
                    return InferMapping(negate.Operand);
                case BinaryExpression { NodeType: ExpressionType.Add or ExpressionType.AddChecked or ExpressionType.Subtract
                    or ExpressionType.SubtractChecked or ExpressionType.Multiply or ExpressionType.MultiplyChecked
                    or ExpressionType.Divide or ExpressionType.Coalesce } binary:
                    return InferMapping(binary.Left) ?? InferMapping(binary.Right);
                case ConditionalExpression conditional:
                    return InferMapping(conditional.IfTrue) ?? InferMapping(conditional.IfFalse);
                default:
                    return null;
            }
        }

        // The mapping of a column reference, without the refusals: those come when the node itself is translated.
        private RelationalTypeMapping? TryResolveMapping(MemberExpression member) {
            try {
                return ResolveColumn(member).Column.Mapping;
            }
            catch (NotSupportedException) {
                return null;
            }
        }

        public NotSupportedException Refused(Expression node, string reason) {
            return new NotSupportedException(
                $"The expression '{node}' in '{lambda}', passed to {method} in the upsert of '{Entity}', cannot be " +
                $"translated: {reason}. {char.ToUpperInvariant(Grammar[0])}{Grammar[1..]}. Nothing was sent to the database.");
        }
    }

    private RelationalTypeMapping MappingFor(Type type, Expression? node) {
        return _mappingSource.FindMapping(type)
               ?? throw new NotSupportedException(
                   $"The value of type '{type.Name}'{(node is null ? "" : $" in '{node}'")} has no type mapping, so it " +
                   "cannot be sent as a parameter. Nothing was sent to the database.");
    }

    private static Type Strip(Type type) {
        return Nullable.GetUnderlyingType(type) ?? type;
    }

    private static bool Fits(RelationalTypeMapping mapping, Type type) {
        return Strip(mapping.ClrType) == Strip(type);
    }

    private static readonly HashSet<Type> NumericTypes = [
        typeof(byte), typeof(short), typeof(int), typeof(long), typeof(float), typeof(double), typeof(decimal)
    ];

    // The types whose operators order as PostgreSQL orders their columns; Guid is not among them (the byte order
    // of uuid differs from Guid's comparison).
    private static readonly HashSet<Type> OrderedTypes = [
        typeof(decimal), typeof(DateTime), typeof(DateTimeOffset), typeof(DateOnly), typeof(TimeOnly), typeof(TimeSpan)
    ];

    // C#'s implicit numeric conversions among the numeric types that translate.
    private static bool IsWidening(Type from, Type to) {
        if (!NumericTypes.Contains(from) || !NumericTypes.Contains(to) || from == to) return false;
        if (to == typeof(decimal)) return from != typeof(float) && from != typeof(double);
        if (from == typeof(decimal)) return false;
        return Rank(from) < Rank(to);

        static int Rank(Type type) {
            return Array.IndexOf([typeof(byte), typeof(short), typeof(int), typeof(long), typeof(float), typeof(double)], type);
        }
    }

    private sealed record ColumnReference(string ColumnName, bool CanBeNull, RelationalTypeMapping Mapping);

    private sealed class ParameterFinder(ParameterExpression stored, ParameterExpression incoming) : ExpressionVisitor {
        public bool Found { get; private set; }

        protected override Expression VisitParameter(ParameterExpression node) {
            if (node == stored || node == incoming) Found = true;
            return node;
        }
    }
}
