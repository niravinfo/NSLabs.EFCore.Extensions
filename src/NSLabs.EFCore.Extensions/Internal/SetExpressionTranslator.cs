using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal static class SetExpressionTranslator
{
    // Evaluate delegates to ExpressionEvaluatorCache: structural fast paths +
    // shape-keyed operator/getter caches (P2).

    public static SqlNode Translate(LambdaExpression valueExpression, IEntityType entityType, ParameterExpression entityParameter)
    {
        ArgumentNullException.ThrowIfNull(valueExpression);
        ArgumentNullException.ThrowIfNull(entityParameter);
        return AsBoolValue(TranslateNode(valueExpression.Body, entityType, entityParameter));
    }

    // JSON per-path patch values bypass bool-root wrapping: the patch
    // functions take the value expression as-is (BoolValue wrapping there
    // would change the stored JSON representation). Column assignments use
    // Translate above.
    internal static SqlNode TranslatePatchValue(LambdaExpression valueExpression, IEntityType entityType, ParameterExpression entityParameter)
    {
        ArgumentNullException.ThrowIfNull(valueExpression);
        ArgumentNullException.ThrowIfNull(entityParameter);
        return TranslateNode(valueExpression.Body, entityType, entityParameter);
    }

    // A bool-valued SET root (LIKE predicate, comparison, AND/OR/NOT root,
    // bare bool column/JSON/navigation read) is wrapped so SQL Server
    // receives a value form instead of a bare predicate (SqlBoolValueNode).
    // Nested occurrences (ternary tests, logical operands) are already
    // predicate-shaped via AsBooleanPredicate and stay unwrapped.
    private static SqlNode AsBoolValue(SqlNode node) => node switch
    {
        SqlLikeNode => new SqlBoolValueNode(AsBooleanPredicate(node)),
        SqlBinaryNode binary when binary.Operator is SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual
            or SqlBinaryOperator.LessThan or SqlBinaryOperator.LessThanOrEqual
            or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterThanOrEqual
            or SqlBinaryOperator.And or SqlBinaryOperator.Or => new SqlBoolValueNode(AsBooleanPredicate(node)),
        SqlNotNode => new SqlBoolValueNode(AsBooleanPredicate(node)),
        SqlBooleanNode => new SqlBoolValueNode(node),
        SqlNullCheckNode => new SqlBoolValueNode(node),
        SqlColumnNode column when IsBoolClrType(column.Property.ClrType) => new SqlBoolValueNode(AsBooleanPredicate(node)),
        SqlJsonValueNode json when IsBoolClrType(json.ScalarProperty.ClrType) => new SqlBoolValueNode(AsBooleanPredicate(node)),
        SqlNavigationNode navigation when SqlOperand.TerminalProperty(navigation) is { } terminal && IsBoolClrType(terminal.ClrType)
            => new SqlBoolValueNode(AsBooleanPredicate(node)),
        _ => node
    };

    private static SqlNode TranslateNode(Expression node, IEntityType entityType, ParameterExpression entityParameter)
        => node switch
        {
            ConstantExpression constant => new SqlParameterNode(NormalizeParamValue(constant.Value)),
            MemberExpression member => TranslateMember(member, entityType, entityParameter),
            UnaryExpression unary => TranslateUnary(unary, entityType, entityParameter),
            BinaryExpression binary => TranslateBinary(binary, entityType, entityParameter),
            ConditionalExpression conditional => TranslateConditional(conditional, entityType, entityParameter),
            MethodCallExpression methodCall => TranslateMethodCall(methodCall, entityType, entityParameter),
            _ when !ReferencesEntity(node, entityParameter) => new SqlParameterNode(NormalizeParamValue(Evaluate(node))),
            _ => throw new NotSupportedException(
                $"Computed SET expression node '{node.NodeType}' is not supported. Node: '{node}'. Supported: column references (x.Prop), captured variables, arithmetic (+, -, *, /, %), string concat (+), conditional (? :), coalesce (??), string methods (ToUpper, ToLower, Trim, Substring, Replace, Concat), Math (Abs, Ceiling, Floor, Round, Min, Max), and numeric conversions.")
        };

    private static SqlNode TranslateMember(MemberExpression member, IEntityType entityType, ParameterExpression entityParameter)
    {
        if (member.Expression == entityParameter)
        {
            var property = ResolveProperty(member, entityType);
            return new SqlColumnNode(property);
        }

        // String Length: x.Name.Length -> LEN(x.Name)
        if (member.Member.Name == "Length" && member.Member.DeclaringType == typeof(string) && member.Expression is not null)
        {
            if (ReferencesEntity(member.Expression, entityParameter))
            {
                var inner = TranslateNode(member.Expression, entityType, entityParameter);
                return new SqlMethodCallNode("LEN", [inner]);
            }
        }

        // Date/time parts: x.CreatedAt.Year, x.Contact.Created.Year, a part over
        // a navigation terminal (inner recursion builds the subquery read).
        if (member.Expression is not null && ReferencesEntity(member.Expression, entityParameter)
            && EntityMemberResolver.TryParseDatePart(member.Member, out var datePart))
        {
            var dateInner = TranslateNode(member.Expression, entityType, entityParameter);
            return new SqlDatePartNode(datePart, dateInner);
        }

        if (member.Member.DeclaringType == typeof(TimeSpan) && member.Expression is not null
            && ReferencesEntity(member.Expression, entityParameter))
        {
            throw new NotSupportedException(
                $"TimeSpan member '{member.Member.Name}' is not supported in computed SET expressions; EF Core does not translate it for this operation.");
        }

        // Nested member chains rooted at the entity parameter (x.Details.Zone, x.Profile.DisplayName).
        // Captured-variable closures also take this branch but fail TryExtractMemberChain, which
        // requires the chain to terminate in the lambda parameter itself.
        if (ReferencesEntity(member.Expression, entityParameter))
        {
            var chain = new List<System.Reflection.MemberInfo>(2);
            if (EntityMemberResolver.TryExtractMemberChain(member, entityParameter, chain))
            {
                return TranslateNestedMember(member, entityType, chain);
            }
        }

        // Captured closure or static member without entity reference -> parameter
        if (!ReferencesEntity(member, entityParameter))
        {
            var value = NormalizeParamValue(Evaluate(member));
            return new SqlParameterNode(value);
        }

        throw new NotSupportedException(
            $"Member access '{member}' is not supported in computed SET expressions. Only direct entity property access (x.Prop), x.Prop.Length, and captured variables are supported.");
    }

    private static SqlNode TranslateNestedMember(MemberExpression member, IEntityType entityType, List<System.Reflection.MemberInfo> chain)
    {
        var resolution = EntityMemberResolver.ResolveChain(entityType, chain);
        if (resolution.Kind == MemberResolutionKind.ScalarColumn)
        {
            return new SqlColumnNode(resolution.ScalarProperty!);
        }

        if (resolution.Kind is MemberResolutionKind.ReferenceNavigation or MemberResolutionKind.CollectionNavigation)
        {
            // The chain hits a navigation hop: fold the chain from the root into correlated
            // scalar subqueries. The tail starts at index 0, not at the navigation hop:
            // prefix hops before the first navigation can only be owned/complex hops, which
            // the tail already walks, while departing at the navigation index would wrongly
            // resolve that hop against the root entity (e.g. x.Child.Warehouse.Code reported
            // 'Root.Warehouse' as missing). Hop resolution is cached per metadata, so the
            // rewalk is dictionary hits only. A collection hop terminates the walk with its
            // own message.
            return TranslateNavigationTail(entityType, chain, 0, member);
        }

        if (resolution.Kind == MemberResolutionKind.JsonScalar)
        {
            return ToJsonValueNode(resolution);
        }

        // Whole JSON containers are the JSON-write tier; the message is the
        // pre-resolver diagnostic for nested member accesses, kept unchanged.
        throw new NotSupportedException(
            $"Member access '{member}' is not supported in computed SET expressions. Only direct entity property access (x.Prop), x.Prop.Length, and captured variables are supported.");
    }


    private static SqlJsonValueNode ToJsonValueNode(MemberResolution resolution)
        => new(resolution.ContainerColumnName!, resolution.JsonPath!, resolution.ScalarProperty!);

    /// <summary>
    /// Resolves the tail of the chain (from the navigation hop at <paramref name="index"/> on)
    /// into nested <see cref="SqlNavigationNode"/>s: each reference hop wraps the remaining
    /// tail resolved against the related entity, until a terminal scalar column. Complex
    /// hops inside the tail continue the walk (they flatten into related-table columns);
    /// members nested inside a JSON container accumulate the container-relative path prefix
    /// the root walk (<see cref="EntityMemberResolver.ResolveChain"/>) builds, so a nested
    /// JSON scalar reads at its full path, and a JSON scalar with further members throws
    /// instead of silently truncating the chain. Whole JSON containers keep the generic
    /// diagnostic.
    /// </summary>
    private static SqlNode TranslateNavigationTail(ITypeBase departure, IReadOnlyList<System.Reflection.MemberInfo> chain, int index, MemberExpression member, string? jsonContainerMember = null, string? jsonPrefix = null)
    {
        if (index < 0 || index >= chain.Count)
        {
            // The navigation itself is the terminal value of the SET expression; a whole
            // related entity is not a scalar. Existing diagnostic, kept unchanged.
            throw new NotSupportedException(
                $"Member access '{member}' is not supported in computed SET expressions. Only direct entity property access (x.Prop), x.Prop.Length, and captured variables are supported.");
        }

        var hop = departure is IEntityType entityType
            ? EntityMemberResolver.Resolve(entityType, chain[index])
            : EntityMemberResolver.Resolve((IComplexType)departure, chain[index]);

        switch (hop.Kind)
        {
            case MemberResolutionKind.ScalarColumn:
                if (index == chain.Count - 1)
                {
                    return new SqlColumnNode(hop.ScalarProperty!);
                }

                // Scalar mid-chain cannot be traversed; same diagnostic the resolver's walk emits.
                throw new InvalidOperationException(
                    $"Property '{departure.DisplayName()}.{chain[index + 1].Name}' is not part of the EF model and cannot be used in bulk operations.");

            case MemberResolutionKind.ReferenceNavigation:
            {
                var navigation = hop.Navigation!;
                var foreignKey = navigation.ForeignKey;
                // Inner/outer join side: the declaring side of the FK is the side the subquery
                // correlates FROM (outer) when it is the departure side. Navigations resolve
                // from entity types only, so the cast above already established the entity.
                var foreignKeyOnOuter = foreignKey.DeclaringEntityType.IsAssignableFrom((IEntityType)departure);
                var inner = TranslateNavigationTail(navigation.TargetEntityType, chain, index + 1, member);
                return new SqlNavigationNode(navigation, foreignKeyOnOuter, inner);
            }

            case MemberResolutionKind.ComplexMember:
            {
                // Mirror ResolveChain's container bookkeeping: the first JSON container hop
                // is the column (it travels on the terminal hop), not a path segment; every
                // nested complex hop after it is one prefix segment. The state resets at
                // each navigation hop because the inner tail reads a different table.
                var containerMember = jsonContainerMember;
                var prefix = jsonPrefix;
                if (containerMember is null && hop.ContainerColumnName is not null && hop.JsonPath is { } containerName)
                {
                    containerMember = containerName;
                }
                else if (containerMember is not null)
                {
                    var segment = hop.NextType?.GetJsonPropertyName() ?? chain[index].Name;
                    EntityMemberResolver.ValidateJsonPathSegment(segment);
                    prefix = prefix is null ? segment : prefix + "." + segment;
                }

                return TranslateNavigationTail(hop.NextType!, chain, index + 1, member, containerMember, prefix);
            }

            case MemberResolutionKind.CollectionNavigation:
                throw new NotSupportedException(
                    $"Member access '{member}' traverses a collection navigation and cannot be read in computed SET expressions. Only reference navigations (x.Related.Scalar) are supported.");

            case MemberResolutionKind.JsonScalar:
                // JSON scalar terminal inside a navigation tail: the value read composes
                // inside the correlated subquery like any other terminal (nav + JSON), at
                // the full container-relative path accumulated above. A JSON scalar is
                // terminal: further members (e.g. x.Order.Contact.Created.Year) would
                // silently truncate the chain, so throw the same mid-chain diagnostic
                // the root walk and the ScalarColumn guard above use.
                if (index != chain.Count - 1)
                {
                    throw new InvalidOperationException(
                        $"Property '{departure.DisplayName()}.{chain[index + 1].Name}' is not part of the EF model and cannot be used in bulk operations.");
                }

                return jsonPrefix is null
                    ? ToJsonValueNode(hop)
                    : ToJsonValueNode(hop with { JsonPath = "$." + jsonPrefix + "." + hop.JsonPath!.Substring(2) });

            default:
                // Whole JSON container terminal: JSON writes are a later tier; keep the generic diagnostic.
                throw new NotSupportedException(
                    $"Member access '{member}' is not supported in computed SET expressions. Only direct entity property access (x.Prop), x.Prop.Length, and captured variables are supported.");
        }
    }

    private static SqlNode TranslateConditional(ConditionalExpression conditional, IEntityType entityType, ParameterExpression entityParameter)
    {
        var test = TranslateNode(conditional.Test, entityType, entityParameter);
        test = AsBooleanPredicate(test);
        var ifTrue = TranslateNode(conditional.IfTrue, entityType, entityParameter);
        var ifFalse = TranslateNode(conditional.IfFalse, entityType, entityParameter);
        return new SqlConditionalNode(test, ifTrue, ifFalse);
    }

    private static SqlNode AsBooleanPredicate(SqlNode node)
    {
        if (node is SqlColumnNode col && IsBoolClrType(col.Property.ClrType))
        {
            return new SqlBooleanNode(col.Property);
        }

        // A bare bool JSON read or navigation subquery must not land in a boolean
        // context raw: SQL Server rejects a non-predicate there (CASE WHEN / NOT /
        // AND / OR). Compare it against one TRUE parameter, the same shape the
        // column wrap gives via SqlBooleanNode ("[Col] = 1"). PostgreSQL/SQLite
        // also accept the comparison, so no provider special-casing is needed.
        // The terminal check unwraps the whole navigation chain: a multi-hop read
        // is SqlNavigationNode{ SqlNavigationNode{ ... terminal } }.
        return UnwrapNavigation(node) switch
        {
            SqlColumnNode terminalCol when IsBoolClrType(terminalCol.Property.ClrType) => TrueComparison(node),
            SqlJsonValueNode json when IsBoolClrType(json.ScalarProperty.ClrType) => TrueComparison(node),
            _ => node
        };
    }

    /// <summary>
    /// The terminal node of a navigation read: follows <see cref="SqlNavigationNode.Inner"/>
    /// to the end of the chain (a column or a JSON read). Non-navigation nodes return
    /// themselves, so direct reads and navigation reads share one terminal shape at the
    /// call sites. Translation-time only; the walk is over the (tiny) navigation chain.
    /// </summary>
    private static SqlNode UnwrapNavigation(SqlNode node)
    {
        while (node is SqlNavigationNode or SqlCastNode)
        {
            node = node is SqlNavigationNode nav ? nav.Inner : ((SqlCastNode)node).Inner;
        }

        return node;
    }

    private static bool IsBoolClrType(Type type)
        => type == typeof(bool) || type == typeof(bool?);

    private static SqlNode TrueComparison(SqlNode node)
        => new SqlBinaryNode(SqlBinaryOperator.Equal, node, new SqlParameterNode(true));

    private static SqlNode TranslateMethodCall(MethodCallExpression call, IEntityType entityType, ParameterExpression entityParameter)
    {
        if (!ReferencesEntity(call, entityParameter))
        {
            return new SqlParameterNode(NormalizeParamValue(Evaluate(call)));
        }

        // String instance methods
        if (call.Method.DeclaringType == typeof(string))
        {
            switch (call.Method.Name)
            {
                case "Contains" when call.Object is not null && call.Arguments.Count == 1:
                {
                    var pattern = Evaluate(call.Arguments[0]) as string;
                    if (pattern is null) throw new NotSupportedException("string.Contains with null pattern is not supported in computed SET expressions.");
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    return new SqlLikeNode(target, SqlOperand.TerminalProperty(target), pattern, SqlLikeKind.Contains);
                }
                case "StartsWith" when call.Object is not null && call.Arguments.Count == 1:
                {
                    var pattern = Evaluate(call.Arguments[0]) as string;
                    if (pattern is null) throw new NotSupportedException("string.StartsWith with null pattern is not supported in computed SET expressions.");
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    return new SqlLikeNode(target, SqlOperand.TerminalProperty(target), pattern, SqlLikeKind.StartsWith);
                }
                case "EndsWith" when call.Object is not null && call.Arguments.Count == 1:
                {
                    var pattern = Evaluate(call.Arguments[0]) as string;
                    if (pattern is null) throw new NotSupportedException("string.EndsWith with null pattern is not supported in computed SET expressions.");
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    return new SqlLikeNode(target, SqlOperand.TerminalProperty(target), pattern, SqlLikeKind.EndsWith);
                }
                case "Equals" when call.Object is not null && call.Arguments.Count == 1:
                {
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    var value = NormalizeParamValue(Evaluate(call.Arguments[0]));
                    if (value is null)
                    {
                        return SqlNullCheckNode.ForOperand(target, isNotNull: false);
                    }
                    return new SqlBinaryNode(SqlBinaryOperator.Equal, target, new SqlParameterNode(ConvertBoolEqualsParameter(target, value)));
                }
                case "ToUpper" when call.Object is not null && call.Arguments.Count == 0:
                    return new SqlMethodCallNode("UPPER", [TranslateNode(call.Object, entityType, entityParameter)]);
                case "ToLower" when call.Object is not null && call.Arguments.Count == 0:
                    return new SqlMethodCallNode("LOWER", [TranslateNode(call.Object, entityType, entityParameter)]);
                case "Trim" when call.Object is not null && call.Arguments.Count == 0:
                    return new SqlMethodCallNode("TRIM", [TranslateNode(call.Object, entityType, entityParameter)]);
                case "TrimStart" when call.Object is not null && call.Arguments.Count == 0:
                    return new SqlMethodCallNode("LTRIM", [TranslateNode(call.Object, entityType, entityParameter)]);
                case "TrimEnd" when call.Object is not null && call.Arguments.Count == 0:
                    return new SqlMethodCallNode("RTRIM", [TranslateNode(call.Object, entityType, entityParameter)]);
                case "Substring" when call.Object is not null && (call.Arguments.Count == 1 || call.Arguments.Count == 2):
                {
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    var start = TranslateNode(call.Arguments[0], entityType, entityParameter);
                    // C# 0-based -> SQL 1-based: start+1
                    start = AddOne(start);
                    if (call.Arguments.Count == 1)
                    {
                        // SUBSTRING(col, start+1, LEN(col))
                        var len = new SqlMethodCallNode("LEN", [target]);
                        return new SqlMethodCallNode("SUBSTRING", [target, start, len]);
                    }
                    else
                    {
                        var length = TranslateNode(call.Arguments[1], entityType, entityParameter);
                        return new SqlMethodCallNode("SUBSTRING", [target, start, length]);
                    }
                }
                case "Replace" when call.Object is not null && call.Arguments.Count == 2:
                {
                    var target = TranslateNode(call.Object, entityType, entityParameter);
                    var oldValue = TranslateNode(call.Arguments[0], entityType, entityParameter);
                    var newValue = TranslateNode(call.Arguments[1], entityType, entityParameter);
                    return new SqlMethodCallNode("REPLACE", [target, oldValue, newValue]);
                }
                case "Concat" when call.Method.IsStatic:
                {
                    // EF Core pattern: manual loop vs Select.ToList; avoids enumerator alloc per CONCAT
                    var args = new List<SqlNode>(call.Arguments.Count);
                    for (var i = 0; i < call.Arguments.Count; i++)
                    {
                        args.Add(TranslateNode(call.Arguments[i], entityType, entityParameter));
                    }

                    return new SqlMethodCallNode("CONCAT", args);
                }
            }
        }

        // Math methods
        if (call.Method.DeclaringType == typeof(Math) || call.Method.DeclaringType == typeof(MathF))
        {
            switch (call.Method.Name)
            {
                case "Abs" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ABS", [TranslateNode(call.Arguments[0], entityType, entityParameter)]);
                case "Ceiling" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("CEILING", [TranslateNode(call.Arguments[0], entityType, entityParameter)]);
                case "Floor" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("FLOOR", [TranslateNode(call.Arguments[0], entityType, entityParameter)]);
                case "Round" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ROUND", [TranslateNode(call.Arguments[0], entityType, entityParameter), new SqlParameterNode(0)]);
                case "Round" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("ROUND", [TranslateNode(call.Arguments[0], entityType, entityParameter), TranslateNode(call.Arguments[1], entityType, entityParameter)]);
                case "Truncate" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ROUND", [TranslateNode(call.Arguments[0], entityType, entityParameter), new SqlParameterNode(0), new SqlParameterNode(1)]);
                case "Min" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("LEAST", [TranslateNode(call.Arguments[0], entityType, entityParameter), TranslateNode(call.Arguments[1], entityType, entityParameter)]);
                case "Max" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("GREATEST", [TranslateNode(call.Arguments[0], entityType, entityParameter), TranslateNode(call.Arguments[1], entityType, entityParameter)]);
            }
        }

        throw new NotSupportedException(
            $"Method '{call.Method.DeclaringType?.Name}.{call.Method.Name}' is not supported in computed SET expressions. Supported: string.ToUpper, ToLower, Trim, TrimStart, TrimEnd, Substring, Replace, Concat, Math.Abs, Ceiling, Floor, Round, Truncate, Min, Max, and x.Prop.Length.");
    }

    private static object? ConvertBoolEqualsParameter(SqlNode operand, object? value)
    {
        if (value is null)
        {
            return value;
        }

        var terminal = SqlOperand.TerminalProperty(operand);
        if (terminal is null || (Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType) != typeof(string))
        {
            return value;
        }

        return terminal.DeclaringType.GetContainerColumnName() is not null
            ? ModelBinder.ConvertJsonComparisonParameter(terminal, value)
            : ModelBinder.ConvertToProvider(terminal, value);
    }

    private static SqlNode AddOne(SqlNode node)
        => node switch
        {
            SqlParameterNode p when p.Value is int i => new SqlParameterNode(i + 1),
            SqlParameterNode p when p.Value is long l => new SqlParameterNode(l + 1),
            _ => new SqlBinaryNode(SqlBinaryOperator.Add, node, new SqlParameterNode(1))
        };

    // Cast wrapping mirroring the predicate translator: real casts for
    // entity operands, probed no-ops (int->int, enum->underlying) unwrapped,
    // parameter operands folded by evaluating the whole Convert.
    private static SqlNode AsCast(SqlNode inner, UnaryExpression convert)
    {
        if (inner is SqlParameterNode)
        {
            try
            {
                return new SqlParameterNode(NormalizeParamValue(Evaluate(convert)));
            }
            catch (Exception)
            {
                return inner;
            }
        }

        if (convert.NodeType == ExpressionType.TypeAs)
        {
            return inner is SqlColumnNode typeAsColumn
                ? new SqlColumnNode(typeAsColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        if (convert.Type == typeof(object))
        {
            // Boxing/reference casts to object are stripped: EF emits no CAST
            // for boxed IN items, and for explicit (object) casts on typed
            // columns the column type drives the comparison. (Pre-cast
            // behavior for these shapes.)
            return inner is SqlColumnNode objectColumn
                ? new SqlColumnNode(objectColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var targetType = Nullable.GetUnderlyingType(convert.Type) ?? convert.Type;
        if (targetType.IsEnum)
        {
            // Casts TO an enum type (compiler-generated for enum arithmetic
            // results) are no-ops: EF translates enum values as their
            // underlying store type throughout.
            return inner is SqlColumnNode enumColumn
                ? new SqlColumnNode(enumColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var operandType = Nullable.GetUnderlyingType(convert.Operand.Type) ?? convert.Operand.Type;
        if (operandType == targetType)
        {
            return inner is SqlColumnNode noopColumn
                ? new SqlColumnNode(noopColumn.Property) { ConvertedInTree = true }
                : inner;
        }

        var terminal = SqlOperand.TerminalProperty(inner);
        if (terminal is not null)
        {
            var terminalClr = Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType;
            var noOp = terminalClr == targetType
                || (terminalClr.IsEnum && Enum.GetUnderlyingType(terminalClr) == targetType);
            if (noOp)
            {
                return inner is SqlColumnNode termColumn
                    ? new SqlColumnNode(termColumn.Property) { ConvertedInTree = true }
                    : inner;
            }
        }

        return new SqlCastNode(targetType, inner);
    }

    private static object? ConvertCastParameter(SqlCastNode cast, IProperty terminal, object? value)
    {
        if (value is null)
        {
            return value;
        }

        var valueType = value.GetType();
        var valueClr = Nullable.GetUnderlyingType(valueType) ?? valueType;
        if (valueClr == cast.TargetType)
        {
            return value;
        }

        var terminalClr = Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType;
        if (terminalClr.IsEnum)
        {
            terminalClr = Enum.GetUnderlyingType(terminalClr);
        }

        if (valueClr == terminalClr || terminal.ClrType.IsInstanceOfType(value))
        {
            return terminal.DeclaringType.GetContainerColumnName() is not null
                ? ModelBinder.ConvertJsonComparisonParameter(terminal, value)
                : ModelBinder.ConvertToProvider(terminal, value);
        }

        return value;
    }

    private static SqlNode TranslateUnary(UnaryExpression unary, IEntityType entityType, ParameterExpression entityParameter)
    {
        switch (unary.NodeType)
        {
            case ExpressionType.Convert:
            case ExpressionType.ConvertChecked:
            case ExpressionType.TypeAs:
                return AsCast(TranslateNode(unary.Operand, entityType, entityParameter), unary);

            case ExpressionType.Negate:
            case ExpressionType.NegateChecked:
                var inner = TranslateNode(unary.Operand, entityType, entityParameter);
                return new SqlUnaryNode(SqlUnaryOperator.Negate, inner);

            case ExpressionType.UnaryPlus:
                return TranslateNode(unary.Operand, entityType, entityParameter);

            case ExpressionType.Not:
            {
                var operand = TranslateNode(unary.Operand, entityType, entityParameter);
                // For boolean column, Not => NOT ([Col]=1)
                operand = AsBooleanPredicate(operand);
                return new SqlNotNode(operand);
            }

            default:
                if (!ReferencesEntity(unary, entityParameter))
                {
                    return new SqlParameterNode(NormalizeParamValue(Evaluate(unary)));
                }

                throw new NotSupportedException(
                    $"Unary operator '{unary.NodeType}' is not supported in computed SET expressions. Node: '{unary}'.");
        }
    }

    private static SqlNode TranslateBinary(BinaryExpression node, IEntityType entityType, ParameterExpression entityParameter)
    {
        if (node.NodeType == ExpressionType.Coalesce)
        {
            if (!ReferencesEntity(node, entityParameter))
                return new SqlParameterNode(NormalizeParamValue(Evaluate(node)));
            var left = TranslateNode(node.Left, entityType, entityParameter);
            var right = TranslateNode(node.Right, entityType, entityParameter);
            return new SqlCoalesceNode(left, right);
        }

        if (!ReferencesEntity(node, entityParameter))
        {
            return new SqlParameterNode(NormalizeParamValue(Evaluate(node)));
        }

        var leftNode = TranslateNode(node.Left, entityType, entityParameter);
        var rightNode = TranslateNode(node.Right, entityType, entityParameter);

        // Handle null checks for Equal/NotEqual
        if (node.NodeType is ExpressionType.Equal or ExpressionType.NotEqual)
        {
            var isNotEqual = node.NodeType == ExpressionType.NotEqual;
            if (leftNode is SqlColumnNode lc && rightNode is SqlParameterNode rp && rp.Value is null)
                return new SqlNullCheckNode(lc.Property, isNotNull: isNotEqual);
            if (rightNode is SqlColumnNode rc && leftNode is SqlParameterNode lp && lp.Value is null)
                return new SqlNullCheckNode(rc.Property, isNotNull: isNotEqual);
            // JSON reads: same SQL three-valued-logic hazard as the predicate
            // translator's == null handling; comparisons against null must become
            // IS [NOT] NULL, never a bare = @null RHS (review fix round 1).
            if (leftNode is SqlJsonValueNode jsonL && rightNode is SqlParameterNode rj && rj.Value is null)
                return SqlNullCheckNode.Json(jsonL, isNotNull: isNotEqual);
            if (rightNode is SqlJsonValueNode jsonR && leftNode is SqlParameterNode lj && lj.Value is null)
                return SqlNullCheckNode.Json(jsonR, isNotNull: isNotEqual);
            // Navigation reads: the correlated subquery reads NULL when no related
            // row matches, so == null must test the subquery with IS [NOT] NULL;
            // a bare = @null is UNKNOWN for every row (same hazard as JSON above).
            if (leftNode is SqlNavigationNode navL && rightNode is SqlParameterNode rn && rn.Value is null)
                return SqlNullCheckNode.ForNavigation(navL, isNotNull: isNotEqual);
            if (rightNode is SqlNavigationNode navR && leftNode is SqlParameterNode ln && ln.Value is null)
                return SqlNullCheckNode.ForNavigation(navR, isNotNull: isNotEqual);
            // Cast operands: == null over CAST(...) is IS NULL over the cast
            // expression (a bare = @null would be UNKNOWN for every row).
            if (leftNode is SqlCastNode && rightNode is SqlParameterNode rpCastNull && rpCastNull.Value is null)
                return SqlNullCheckNode.ForOperand(leftNode, isNotNull: isNotEqual);
            if (rightNode is SqlCastNode && leftNode is SqlParameterNode lpCastNull && lpCastNull.Value is null)
                return SqlNullCheckNode.ForOperand(rightNode, isNotNull: isNotEqual);

            // Non-null comparisons convert the parameter through the terminal
            // scalar's converter, exactly like a direct read: a navigation read's
            // terminal is the column/JSON node at the end of its chain, and the stored
            // representation is the provider value (enum-as-string: "Shipped").
            // (Parameters reach here enum-normalized to ints; the helper reconstructs.)
            var leftTerminal = UnwrapNavigation(leftNode);
            var rightTerminal = UnwrapNavigation(rightNode);
            if (leftNode is SqlCastNode leftCastEq && rightNode is SqlParameterNode rpCastEq && rpCastEq.Value is not null
                && SqlOperand.TerminalProperty(leftCastEq) is { } leftCastTerminal)
                rightNode = new SqlParameterNode(ConvertCastParameter(leftCastEq, leftCastTerminal, rpCastEq.Value));
            else if (rightNode is SqlCastNode rightCastEq && leftNode is SqlParameterNode lpCastEq && lpCastEq.Value is not null
                && SqlOperand.TerminalProperty(rightCastEq) is { } rightCastTerminal)
                leftNode = new SqlParameterNode(ConvertCastParameter(rightCastEq, rightCastTerminal, lpCastEq.Value));
            else if (leftTerminal is SqlJsonValueNode jsonLCmp && rightNode is SqlParameterNode rightJsonParam && rightJsonParam.Value is not null)
                rightNode = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonLCmp.ScalarProperty, rightJsonParam.Value));
            else if (rightTerminal is SqlJsonValueNode jsonRCmp && leftNode is SqlParameterNode leftJsonParam && leftJsonParam.Value is not null)
                leftNode = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonRCmp.ScalarProperty, leftJsonParam.Value));
            
            // Value converter handling for Equal/NotEqual
            else if (leftTerminal is SqlColumnNode leftCol && leftCol.ConvertedInTree && rightNode is SqlParameterNode rightParam && rightParam.Value is not null
                && leftCol.Property.ClrType.IsInstanceOfType(rightParam.Value))
            {
                rightNode = new SqlParameterNode(ModelBinder.ConvertToProvider(leftCol.Property, rightParam.Value));
            }
            else if (rightTerminal is SqlColumnNode rightCol && rightCol.ConvertedInTree && leftNode is SqlParameterNode leftParam && leftParam.Value is not null
                     && rightCol.Property.ClrType.IsInstanceOfType(leftParam.Value))
            {
                leftNode = new SqlParameterNode(ModelBinder.ConvertToProvider(rightCol.Property, leftParam.Value));
            }
            // Also handle non-ConvertedInTree converters like predicate does
            else if (leftTerminal is SqlColumnNode lc2 && !lc2.ConvertedInTree && rightNode is SqlParameterNode rp2 && rp2.Value is not null)
            {
                rightNode = new SqlParameterNode(ModelBinder.ConvertToProvider(lc2.Property, rp2.Value));
            }
            else if (rightTerminal is SqlColumnNode rc2 && !rc2.ConvertedInTree && leftNode is SqlParameterNode lp2 && lp2.Value is not null)
            {
                leftNode = new SqlParameterNode(ModelBinder.ConvertToProvider(rc2.Property, lp2.Value));
            }

            return new SqlBinaryNode(isNotEqual ? SqlBinaryOperator.NotEqual : SqlBinaryOperator.Equal, leftNode, rightNode);
        }

        SqlBinaryOperator? op = node.NodeType switch
        {
            ExpressionType.Add or ExpressionType.AddChecked => SqlBinaryOperator.Add,
            ExpressionType.Subtract or ExpressionType.SubtractChecked => SqlBinaryOperator.Subtract,
            ExpressionType.Multiply or ExpressionType.MultiplyChecked => SqlBinaryOperator.Multiply,
            ExpressionType.Divide => SqlBinaryOperator.Divide,
            ExpressionType.Modulo => SqlBinaryOperator.Modulo,
            ExpressionType.LessThan => SqlBinaryOperator.LessThan,
            ExpressionType.LessThanOrEqual => SqlBinaryOperator.LessThanOrEqual,
            ExpressionType.GreaterThan => SqlBinaryOperator.GreaterThan,
            ExpressionType.GreaterThanOrEqual => SqlBinaryOperator.GreaterThanOrEqual,
            ExpressionType.AndAlso => SqlBinaryOperator.And,
            ExpressionType.OrElse => SqlBinaryOperator.Or,
            ExpressionType.And => SqlBinaryOperator.And,
            ExpressionType.Or => SqlBinaryOperator.Or,
            _ => (SqlBinaryOperator?)null
        };

        if (op is not null)
        {
            // For And/Or, ensure boolean predicates
            if (op is SqlBinaryOperator.And or SqlBinaryOperator.Or)
            {
                leftNode = AsBooleanPredicate(leftNode);
                rightNode = AsBooleanPredicate(rightNode);
            }

            // For comparisons, handle converters (same as Equal, through the
            // navigation terminal when the operand is a navigation read)
            if (op is SqlBinaryOperator.LessThan or SqlBinaryOperator.LessThanOrEqual or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterThanOrEqual)
            {
                var leftTerminal = UnwrapNavigation(leftNode);
                var rightTerminal = UnwrapNavigation(rightNode);
                if (leftNode is SqlCastNode leftCastRel && rightNode is SqlParameterNode rpmCast && rpmCast.Value is not null
                    && SqlOperand.TerminalProperty(leftCastRel) is { } leftCastRelTerminal)
                    rightNode = new SqlParameterNode(ConvertCastParameter(leftCastRel, leftCastRelTerminal, rpmCast.Value));
                else if (rightNode is SqlCastNode rightCastRel && leftNode is SqlParameterNode lpmCast && lpmCast.Value is not null
                    && SqlOperand.TerminalProperty(rightCastRel) is { } rightCastRelTerminal)
                    leftNode = new SqlParameterNode(ConvertCastParameter(rightCastRel, rightCastRelTerminal, lpmCast.Value));
                else if (leftTerminal is SqlColumnNode lcc && !lcc.ConvertedInTree && rightNode is SqlParameterNode rpm && rpm.Value is not null)
                    rightNode = new SqlParameterNode(ModelBinder.ConvertToProvider(lcc.Property, rpm.Value));
                else if (rightTerminal is SqlColumnNode rcc && !rcc.ConvertedInTree && leftNode is SqlParameterNode lpm && lpm.Value is not null)
                    leftNode = new SqlParameterNode(ModelBinder.ConvertToProvider(rcc.Property, lpm.Value));
                else if (leftTerminal is SqlJsonValueNode jsonLRel && rightNode is SqlParameterNode rpmJson && rpmJson.Value is not null)
                    rightNode = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonLRel.ScalarProperty, rpmJson.Value));
                else if (rightTerminal is SqlJsonValueNode jsonRRel && leftNode is SqlParameterNode lpmJson && lpmJson.Value is not null)
                    leftNode = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonRRel.ScalarProperty, lpmJson.Value));
            }

            // Value-converter for arithmetic (existing logic)
            if (op is SqlBinaryOperator.Add or SqlBinaryOperator.Subtract or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide or SqlBinaryOperator.Modulo)
            {
                if (leftNode is SqlColumnNode leftColumn && leftColumn.ConvertedInTree && rightNode is SqlParameterNode rightParam && rightParam.Value is not null
                    && leftColumn.Property.ClrType.IsInstanceOfType(rightParam.Value))
                {
                    rightNode = new SqlParameterNode(ModelBinder.ConvertToProvider(leftColumn.Property, rightParam.Value));
                }
                else if (rightNode is SqlColumnNode rightColumn && rightColumn.ConvertedInTree && leftNode is SqlParameterNode leftParam && leftParam.Value is not null
                         && rightColumn.Property.ClrType.IsInstanceOfType(leftParam.Value))
                {
                    leftNode = new SqlParameterNode(ModelBinder.ConvertToProvider(rightColumn.Property, leftParam.Value));
                }
            }

            return new SqlBinaryNode(op.Value, leftNode, rightNode);
        }

        throw new NotSupportedException(
            $"Binary operator '{node.NodeType}' is not supported in computed SET expressions. Supported operators: Add (+), Subtract (-), Multiply (*), Divide (/), Modulo (%), Equal (=), NotEqual (<>), LessThan, GreaterThan, AndAlso (AND), OrElse (OR), Coalesce (??). Node: '{node}'.");
    }

    private static bool ReferencesEntity(Expression node, ParameterExpression entityParameter)
        => node switch
        {
            ParameterExpression parameter => ReferenceEquals(parameter, entityParameter),
            MemberExpression { Expression: not null } member => ReferencesEntity(member.Expression, entityParameter),
            UnaryExpression unary => ReferencesEntity(unary.Operand, entityParameter),
            BinaryExpression binary => ReferencesEntity(binary.Left, entityParameter)
                                       || ReferencesEntity(binary.Right, entityParameter),
            MethodCallExpression call => ReferencesEntityCall(call, entityParameter),
            InvocationExpression invocation => ReferencesEntityInvocation(invocation, entityParameter),
            ConditionalExpression conditional => ReferencesEntity(conditional.Test, entityParameter)
                                                 || ReferencesEntity(conditional.IfTrue, entityParameter)
                                                 || ReferencesEntity(conditional.IfFalse, entityParameter),
            NewArrayExpression newArray => AnyReferencesEntity(newArray.Expressions, entityParameter),
            _ => false
        };

    // EF Core pattern: manual loop vs LINQ Any(predicate) closure alloc
    private static bool ReferencesEntityCall(MethodCallExpression call, ParameterExpression entityParameter)
    {
        if (call.Object is { } target && ReferencesEntity(target, entityParameter))
        {
            return true;
        }

        return AnyReferencesEntity(call.Arguments, entityParameter);
    }

    private static bool ReferencesEntityInvocation(InvocationExpression invocation, ParameterExpression entityParameter)
    {
        if (ReferencesEntity(invocation.Expression, entityParameter))
        {
            return true;
        }

        return AnyReferencesEntity(invocation.Arguments, entityParameter);
    }

    private static bool AnyReferencesEntity(IReadOnlyList<Expression> expressions, ParameterExpression entityParameter)
    {
        for (var i = 0; i < expressions.Count; i++)
        {
            if (ReferencesEntity(expressions[i], entityParameter))
            {
                return true;
            }
        }

        return false;
    }

    private static IProperty ResolveProperty(MemberExpression member, IEntityType entityType)
    {
        var resolution = EntityMemberResolver.Resolve(entityType, member.Member);
        if (resolution.Kind == MemberResolutionKind.CollectionNavigation)
        {
            throw new NotSupportedException(
                $"'{entityType.DisplayName()}.{member.Member.Name}' is a collection navigation and cannot be read in computed SET expressions.");
        }

        if (resolution.Kind == MemberResolutionKind.ReferenceNavigation)
        {
            throw new NotSupportedException(
                $"'{entityType.DisplayName()}.{member.Member.Name}' is a reference navigation and cannot be read as a whole in computed SET expressions; read a scalar through it instead.");
        }

        if (resolution.Kind == MemberResolutionKind.ComplexMember)
        {
            throw new NotSupportedException(
                $"'{entityType.DisplayName()}.{member.Member.Name}' is a whole owned/complex member and cannot be read as a whole in computed SET expressions; read a scalar inside it instead.");
        }

        return resolution.Kind == MemberResolutionKind.ScalarColumn
            ? resolution.ScalarProperty!
            : throw new InvalidOperationException(
                $"Property '{entityType.DisplayName()}.{member.Member.Name}' is not part of the EF model and cannot be used in bulk operations.");
    }

    private static object? Evaluate(Expression expression)
        => ExpressionEvaluatorCache.Evaluate(expression);

    private static object? NormalizeParamValue(object? value)
        => value is Enum enumValue ? Convert.ChangeType(enumValue, Enum.GetUnderlyingType(enumValue.GetType())) : value;
}
