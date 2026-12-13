using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore.Metadata;

namespace NSLabs.EFCore.Extensions.Internal;

internal static class LinqPredicateTranslator
{
    public static SqlNode Translate(LambdaExpression predicate, IEntityType entityType, ParameterExpression entityParameter)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(entityParameter);
        return AsBooleanPredicate(Translate(predicate.Body, entityType, entityParameter));
    }

    private static SqlNode Translate(Expression node, IEntityType entityType, ParameterExpression entityParameter)
        => node switch
        {
            ConstantExpression constant => new SqlParameterNode(constant.Value),
            MemberExpression member => TranslateMember(member, entityType, entityParameter),
            UnaryExpression { NodeType: ExpressionType.Not } not =>
                new SqlNotNode(AsBooleanPredicate(Translate(not.Operand, entityType, entityParameter))),
            UnaryExpression
            {
                NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked or ExpressionType.TypeAs
            } convert => TranslateConverted(convert, entityType, entityParameter),
            BinaryExpression binary => TranslateBinary(binary, entityType, entityParameter),
            MethodCallExpression methodCall => TranslateMethodCall(methodCall, entityType, entityParameter),
            _ when !ReferencesEntity(node, entityParameter) =>
                new SqlParameterNode(Evaluate(node)),
            _ => throw new NotSupportedException($"Predicate construct '{node.NodeType}' is not supported. Node: '{node}'. Supported: == != < <= > >= && || !, string.Contains/StartsWith/EndsWith/Equals, string.IsNullOrEmpty, collection IN (list.Contains(x.Prop)), EF.Functions.Like.")
        };

    private static SqlNode TranslateConverted(UnaryExpression convert, IEntityType entityType, ParameterExpression entityParameter)
    {
        if (convert.Operand is MemberExpression { Expression: ParameterExpression } member
            && member.Expression == entityParameter)
        {
            return new SqlColumnNode(ResolveProperty(member, entityType)) { ConvertedInTree = true };
        }

        return Translate(convert.Operand, entityType, entityParameter);
    }

    private static SqlNode TranslateBinary(BinaryExpression node, IEntityType entityType, ParameterExpression entityParameter)
    {
        var left = Translate(node.Left, entityType, entityParameter);
        var right = Translate(node.Right, entityType, entityParameter);

        switch (node.NodeType)
        {
            case ExpressionType.Equal:
            case ExpressionType.NotEqual:
                var isNotEqual = node.NodeType == ExpressionType.NotEqual;

                if (left is SqlColumnNode leftColumn && right is SqlParameterNode rightParam)
                {
                    if (rightParam.Value is null)
                    {
                        return new SqlNullCheckNode(leftColumn.Property, isNotNull: isNotEqual);
                    }

                    var convertedValue = leftColumn.ConvertedInTree
                        ? rightParam.Value
                        : ModelBinder.ConvertToProvider(leftColumn.Property, rightParam.Value);

                    return new SqlBinaryNode(
                        ToOperator(node.NodeType),
                        left,
                        new SqlParameterNode(convertedValue));
                }

                if (right is SqlColumnNode rightColumn && left is SqlParameterNode leftParam)
                {
                    if (leftParam.Value is null)
                    {
                        return new SqlNullCheckNode(rightColumn.Property, isNotNull: isNotEqual);
                    }

                    var convertedValue = rightColumn.ConvertedInTree
                        ? leftParam.Value
                        : ModelBinder.ConvertToProvider(rightColumn.Property, leftParam.Value);

                    return new SqlBinaryNode(
                        ToOperator(node.NodeType),
                        new SqlParameterNode(convertedValue),
                        right);
                }

                // JSON reads compare against SQL's three-valued logic: a bare
                // JSON_VALUE(...) = @null is UNKNOWN for every row and matches nothing,
                // while C#/EF semantics expect NULL (a path miss or a NULL container) to
                // satisfy == null (review fix round 1).
                if (left is SqlJsonValueNode jsonLeft && right is SqlParameterNode jsonRightParam && jsonRightParam.Value is null)
                {
                    return SqlNullCheckNode.Json(jsonLeft, isNotNull: isNotEqual);
                }

                if (right is SqlJsonValueNode jsonRight && left is SqlParameterNode jsonLeftParam && jsonLeftParam.Value is null)
                {
                    return SqlNullCheckNode.Json(jsonRight, isNotNull: isNotEqual);
                }

                // Non-null JSON comparisons convert the parameter through the terminal
                // scalar's converter, exactly like the column branches above: the stored
                // JSON representation is the provider value (enum-as-string: "Shipped").
                if (left is SqlJsonValueNode jsonLeftCmp && right is SqlParameterNode jsonRightCmpParam && jsonRightCmpParam.Value is not null)
                {
                    right = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonLeftCmp.ScalarProperty, jsonRightCmpParam.Value));
                }
                else if (right is SqlJsonValueNode jsonRightCmp && left is SqlParameterNode jsonLeftCmpParam && jsonLeftCmpParam.Value is not null)
                {
                    left = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonRightCmp.ScalarProperty, jsonLeftCmpParam.Value));
                }

                return new SqlBinaryNode(ToOperator(node.NodeType), left, right);

            case ExpressionType.LessThan:
            case ExpressionType.LessThanOrEqual:
            case ExpressionType.GreaterThan:
            case ExpressionType.GreaterThanOrEqual:
                if (left is SqlColumnNode ltColumn && !ltColumn.ConvertedInTree
                    && right is SqlParameterNode rtParam && rtParam.Value is not null)
                {
                    right = new SqlParameterNode(ModelBinder.ConvertToProvider(ltColumn.Property, rtParam.Value));
                }
                else if (right is SqlColumnNode rtColumn && !rtColumn.ConvertedInTree
                         && left is SqlParameterNode lfParam && lfParam.Value is not null)
                {
                    left = new SqlParameterNode(ModelBinder.ConvertToProvider(rtColumn.Property, lfParam.Value));
                }
                else if (left is SqlJsonValueNode jsonLeftRel && right is SqlParameterNode rtJsonParam && rtJsonParam.Value is not null)
                {
                    right = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonLeftRel.ScalarProperty, rtJsonParam.Value));
                }
                else if (right is SqlJsonValueNode jsonRightRel && left is SqlParameterNode lfJsonParam && lfJsonParam.Value is not null)
                {
                    left = new SqlParameterNode(ModelBinder.ConvertJsonComparisonParameter(jsonRightRel.ScalarProperty, lfJsonParam.Value));
                }

                return new SqlBinaryNode(ToOperator(node.NodeType), left, right);

            case ExpressionType.AndAlso:
                return new SqlBinaryNode(SqlBinaryOperator.And, AsBooleanPredicate(left), AsBooleanPredicate(right));

            case ExpressionType.OrElse:
                return new SqlBinaryNode(SqlBinaryOperator.Or, AsBooleanPredicate(left), AsBooleanPredicate(right));

            default:
                if (!ReferencesEntity(node, entityParameter))
                {
                    return new SqlParameterNode(Evaluate(node));
                }

                throw new NotSupportedException($"Binary operator '{node.NodeType}' is not supported in predicates.");
        }
    }

    private static SqlNode AsBooleanPredicate(SqlNode node)
        => node switch
        {
            SqlColumnNode column => new SqlBooleanNode(column.Property),
            // A bare bool JSON read must not land in a boolean context raw: SQL Server
            // rejects a non-predicate there. Compare against one TRUE parameter, the
            // same shape the column wrap gives ("[Col] = 1"); the other providers emit
            // a native bool parameter, so they all agree without special-casing.
            SqlJsonValueNode json when json.ScalarProperty.ClrType == typeof(bool) || json.ScalarProperty.ClrType == typeof(bool?)
                => new SqlBinaryNode(SqlBinaryOperator.Equal, json, new SqlParameterNode(true)),
            _ => node
        };

    private static SqlNode TranslateMember(MemberExpression member, IEntityType entityType, ParameterExpression entityParameter)
    {
        if (member.Expression == entityParameter)
        {
            var property = ResolveProperty(member, entityType);
            return new SqlColumnNode(property);
        }

        // Nested member chains rooted at the entity parameter (x.Details.City, x.Profile.DisplayName):
        // flattened complex/owned members resolve to ordinary same-table columns. Chains rooted
        // anywhere else (captured closures -> the Evaluate branch below) are unaffected.
        if (ReferencesEntity(member.Expression, entityParameter))
        {
            var chain = new List<System.Reflection.MemberInfo>(2);
            if (EntityMemberResolver.TryExtractMemberChain(member, entityParameter, chain))
            {
                return TranslateNestedMember(member, entityType, chain);
            }
        }

        if (member.Expression is ConstantExpression or MemberExpression or UnaryExpression)
        {
            return new SqlParameterNode(Evaluate(member));
        }

        throw new NotSupportedException($"Member access on '{member.Expression?.NodeType}' is not supported in predicates.");
    }

    private static SqlNode TranslateNestedMember(MemberExpression member, IEntityType entityType, List<System.Reflection.MemberInfo> chain)
    {
        var resolution = EntityMemberResolver.ResolveChain(entityType, chain);
        if (resolution.Kind == MemberResolutionKind.ScalarColumn)
        {
            return new SqlColumnNode(resolution.ScalarProperty!);
        }

        // Navigations are modelled but unsupported in predicates (no join is generated);
        // name the actual navigation kind instead of the not-part-of-the-model diagnostic.
        // JSON reads are emitted so the provider's path function hosts them (JSON_VALUE on SQL Server).
        if (resolution.Kind is MemberResolutionKind.ReferenceNavigation or MemberResolutionKind.CollectionNavigation)
        {
            throw CreateNavigationInPredicateException(entityType, chain, resolution);
        }

        if (resolution.Kind == MemberResolutionKind.JsonScalar)
        {
            return new SqlJsonValueNode(resolution.ContainerColumnName!, resolution.JsonPath!, resolution.ScalarProperty!);
        }

        // Only a whole flattened container reaches here (a whole nested JSON
        // sub-document is named by ResolveChain's own diagnostic above).
        throw WholeContainerInPredicateException(ChainDisplay(entityType, chain), resolution);
    }

    private static SqlNode TranslateMethodCall(MethodCallExpression call, IEntityType entityType, ParameterExpression entityParameter)
    {
        // Non-entity calls -> evaluate as parameter (e.g., string.IsNullOrEmpty on captured variable)
        if (!ReferencesEntity(call, entityParameter))
        {
            return new SqlParameterNode(Evaluate(call));
        }

        // string instance: Contains / StartsWith / EndsWith / Equals
        if (call.Method.DeclaringType == typeof(string))
        {
            if (TryResolvePredicateProperty(call.Object, entityType, entityParameter) is { } property)
            {
                switch (call.Method.Name)
                {
                    case "Contains" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.Contains with null pattern is not supported. Use == null check.");
                        return new SqlLikeNode(new SqlColumnNode(property), property, pattern, SqlLikeKind.Contains);
                    }
                    case "StartsWith" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.StartsWith with null pattern is not supported.");
                        return new SqlLikeNode(new SqlColumnNode(property), property, pattern, SqlLikeKind.StartsWith);
                    }
                    case "EndsWith" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.EndsWith with null pattern is not supported.");
                        return new SqlLikeNode(new SqlColumnNode(property), property, pattern, SqlLikeKind.EndsWith);
                    }
                    case "Equals" when call.Arguments.Count == 1:
                    {
                        var value = Evaluate(call.Arguments[0]);
                        var converted = ModelBinder.ConvertToProvider(property, value);
                        return new SqlBinaryNode(SqlBinaryOperator.Equal, new SqlColumnNode(property), new SqlParameterNode(converted));
                    }
                }
            }

            // static string.IsNullOrEmpty / IsNullOrWhiteSpace
            if (call.Method.IsStatic && call.Object is null && call.Arguments.Count == 1
                && TryResolvePredicateProperty(call.Arguments[0], entityType, entityParameter) is { } prop)
            {
                switch (call.Method.Name)
                {
                    case "IsNullOrEmpty":
                        return new SqlBinaryNode(SqlBinaryOperator.Or, new SqlNullCheckNode(prop, isNotNull: false), new SqlBinaryNode(SqlBinaryOperator.Equal, new SqlColumnNode(prop), new SqlParameterNode(""))) ;
                    case "IsNullOrWhiteSpace":
                        // (col IS NULL OR LTRIM(RTRIM(col)) = '')
                        var trimmed = new SqlMethodCallNode("TRIM", [new SqlColumnNode(prop)]);
                        return new SqlBinaryNode(SqlBinaryOperator.Or, new SqlNullCheckNode(prop, isNotNull: false), new SqlBinaryNode(SqlBinaryOperator.Equal, trimmed, new SqlParameterNode("")));
                }
            }
        }

        // EF.Functions.Like extension: DbFunctionsExtensions.Like(this DbFunctions _, string match, string pattern)
        if (call.Method.Name == "Like" && call.Arguments.Count >= 2)
        {
            // Check if declaring type is DbFunctionsExtensions
            var decl = call.Method.DeclaringType?.FullName;
            if (decl is not null && decl.Contains("DbFunctionsExtensions"))
            {
                // Arguments: [DbFunctions, matchExpression, pattern]
                var matchArg = call.Arguments.Count == 3 ? call.Arguments[1] : call.Arguments[0];
                var patternArg = call.Arguments.Count == 3 ? call.Arguments[2] : call.Arguments[1];
                if (TryResolvePredicateProperty(matchArg, entityType, entityParameter) is { } prop)
                {
                    var pattern = Evaluate(patternArg) as string ?? throw new NotSupportedException("EF.Functions.Like pattern must be a constant string.");
                    return new SqlLikeNode(new SqlColumnNode(prop), prop, pattern, SqlLikeKind.Like);
                }
            }
        }

        // Collection IN: list.Contains(entity.Prop) or Enumerable.Contains(list, entity.Prop) or MemoryExtensions.Contains(ReadOnlySpan, item)
        if (call.Method.Name == "Contains")
        {
            // Unwrap implicit conversion int[] -> ReadOnlySpan<int> for MemoryExtensions.Contains
            static Expression UnwrapImplicit(Expression expr)
            {
                if (expr is MethodCallExpression m && m.Method.Name == "op_Implicit" && m.Arguments.Count == 1)
                    return m.Arguments[0];
                return expr;
            }

            // Instance form: List<T>.Contains(T item) or HashSet<T>.Contains
            if (call.Object is not null && call.Arguments.Count == 1)
            {
                var collectionExpr = UnwrapImplicit(call.Object);
                var itemExpr = call.Arguments[0];
                if (!ReferencesEntity(collectionExpr, entityParameter) && ReferencesEntity(itemExpr, entityParameter) && TryResolvePredicateProperty(itemExpr, entityType, entityParameter) is { } prop)
                {
                    var collection = Evaluate(collectionExpr) as System.Collections.IEnumerable;
                    if (collection is null) throw new NotSupportedException("Contains collection is null.");
                    var values = new List<object?>();
                    foreach (var v in collection) values.Add(ModelBinder.ConvertToProvider(prop, v));
                    return new SqlInNode(new SqlColumnNode(prop), prop, values);
                }
            }

            // Static form: Enumerable.Contains<T>(IEnumerable<T> source, T item),
            // MemoryExtensions.Contains<T>(ReadOnlySpan<T>, T), or its 3-arg overload
            // with an IEqualityComparer<T> (which the compiler picks for some element
            // types, e.g. enums; verified via expression dump).
            if (call.Object is null && (call.Arguments.Count == 2 || call.Arguments.Count == 3))
            {
                if (call.Arguments.Count == 3 && !IsDefaultEqualityComparer(call))
                {
                    throw new NotSupportedException(
                        "Contains with a custom IEqualityComparer<T> is not supported in predicates; SQL IN uses the database comparison semantics.");
                }

                var sourceExpr = UnwrapImplicit(call.Arguments[0]);
                var itemExpr = call.Arguments[1];
                if (!ReferencesEntity(sourceExpr, entityParameter) && ReferencesEntity(itemExpr, entityParameter) && TryResolvePredicateProperty(itemExpr, entityType, entityParameter) is { } prop)
                {
                    var collection = Evaluate(sourceExpr) as System.Collections.IEnumerable;
                    if (collection is null) throw new NotSupportedException("Contains source is null.");
                    var values = new List<object?>();
                    foreach (var v in collection) values.Add(ModelBinder.ConvertToProvider(prop, v));
                    return new SqlInNode(new SqlColumnNode(prop), prop, values);
                }
            }
        }

        // Fallback: if method doesn't reference entity after all, evaluate
        if (!ReferencesEntity(call, entityParameter))
        {
            return new SqlParameterNode(Evaluate(call));
        }

        throw new NotSupportedException($"Method '{call.Method.DeclaringType?.Name}.{call.Method.Name}' is not supported in predicates. Supported: string.Contains/StartsWith/EndsWith/Equals, string.IsNullOrEmpty/IsNullOrWhiteSpace, collection.Contains (IN), EF.Functions.Like.");
    }

    // Resolves a predicate-helper operand (string receiver, IsNullOrEmpty
    // argument, EF.Functions.Like match, or collection.Contains item) to its
    // scalar property: a direct root member (fast path, unchanged semantics) or
    // a flattened nested chain (x.Details.City), which binds the same column the
    // equality path binds. Returns null for non-entity-rooted operands so the
    // caller falls through to the existing unsupported-method diagnostic.
    // JSON scalars and whole containers throw naming the actual shape instead:
    // SqlLikeNode/SqlInNode host plain columns only, so a JSON receiver is a loud
    // limitation rather than a silent miss.
    private static IProperty? TryResolvePredicateProperty(Expression? expression, IEntityType entityType, ParameterExpression entityParameter)
    {
        // Unwrap implicit conversions (e.g. Convert(x.Member) for a nullable
        // element type against a non-nullable column) so the §4.1 null-drop rule
        // for non-nullable columns stays reachable on nested members too. The
        // reverse (List<int> vs int? member) does not compile, so no other
        // convertible shape can occur.
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert)
        {
            expression = convert.Operand;
        }

        if (expression is not MemberExpression member)
        {
            return null;
        }

        if (member.Expression == entityParameter)
        {
            return ResolveProperty(member, entityType);
        }

        if (!ReferencesEntity(member, entityParameter))
        {
            return null;
        }

        var chain = new List<System.Reflection.MemberInfo>(2);
        if (!EntityMemberResolver.TryExtractMemberChain(member, entityParameter, chain))
        {
            return null;
        }

        var resolution = EntityMemberResolver.ResolveChain(entityType, chain);
        return resolution.Kind switch
        {
            MemberResolutionKind.ScalarColumn => resolution.ScalarProperty,
            MemberResolutionKind.ReferenceNavigation or MemberResolutionKind.CollectionNavigation
                => throw CreateNavigationInPredicateException(entityType, chain, resolution),
            MemberResolutionKind.JsonScalar
                => throw new NotSupportedException($"JSON member '{member}' cannot be used with this predicate helper; string, collection-IN and EF.Functions.Like predicates on JSON members are not supported yet. Use an equality or relational comparison on the JSON member instead."),
            MemberResolutionKind.ComplexMember
                => throw WholeContainerInPredicateException(ChainDisplay(entityType, chain), resolution),
            _ => null
        };
    }

    private static string ChainDisplay(IEntityType entityType, IReadOnlyList<System.Reflection.MemberInfo> chain)
        => $"{entityType.DisplayName()}.{string.Join(".", chain.Select(m => m.Name))}";

    private static NotSupportedException WholeContainerInPredicateException(string display, MemberResolution resolution)
        => new($"'{display}' is a whole {(resolution.ContainerColumnName is not null ? "JSON" : "flattened owned/complex")} container; whole-container values, including whole-container null checks, are not supported in predicates. Compare or check a member inside the container instead.");

    // MemoryExtensions.Contains 3-arg form: only the default comparer preserves SQL
    // IN semantics. A null comparer means default semantics (supported); any other
    // instance cannot be honored in SQL and fails with a clear error above.
    private static bool IsDefaultEqualityComparer(MethodCallExpression call)
    {
        var comparer = Evaluate(call.Arguments[2]);
        if (comparer is null)
        {
            return true;
        }

        var elementType = call.Method.GetGenericArguments().FirstOrDefault();
        if (elementType is null)
        {
            return false;
        }

        return Equals(comparer, ExpressionEvaluatorCache.GetDefaultEqualityComparer(elementType));
    }

    private static string EscapeLike(string pattern)
    {
        // EF Core pattern: single-pass StringBuilderCache vs 3x Replace (3 string allocs); for string.Contains/StartsWith/EndsWith LIKE
        // Fast-path: no special chars -> return original (no alloc); EF Core SearchValues pattern manual
        if (pattern.IndexOf('[') < 0 && pattern.IndexOf('%') < 0 && pattern.IndexOf('_') < 0)
        {
            return pattern;
        }

        var sb = StringBuilderCache.Acquire(pattern.Length + 8);
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '[') sb.Append("[[]");
            else if (c == '%') sb.Append("[%]");
            else if (c == '_') sb.Append("[_]");
            else sb.Append(c);
        }

        return StringBuilderCache.GetStringAndRelease(sb);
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

    // EF Core pattern: manual loop vs LINQ Any(predicate) closure alloc; hot path per predicate node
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
        if (resolution.Kind == MemberResolutionKind.ScalarColumn)
        {
            return resolution.ScalarProperty!;
        }

        if (resolution.Kind is MemberResolutionKind.ReferenceNavigation or MemberResolutionKind.CollectionNavigation)
        {
            throw NavigationNotSupportedInPredicate(
                $"{entityType.DisplayName()}.{member.Member.Name}",
                isCollection: resolution.Kind == MemberResolutionKind.CollectionNavigation);
        }

        if (resolution.Kind == MemberResolutionKind.ComplexMember)
        {
            // Whole-container values (including null checks like x.Contact == null)
            // are mapped members, not missing ones: name the actual shape.
            throw WholeContainerInPredicateException($"{entityType.DisplayName()}.{member.Member.Name}", resolution);
        }

        throw new InvalidOperationException(
            $"Property '{entityType.DisplayName()}.{member.Member.Name}' is not part of the EF model and cannot be used in bulk operations.");
    }

    private static NotSupportedException NavigationNotSupportedInPredicate(string navigation, bool isCollection)
        => new(isCollection
            ? $"'{navigation}' is a collection navigation and cannot be used in a Where predicate. Collection navigations are not supported in bulk operations."
            : $"'{navigation}' is a reference navigation and cannot be used in a Where predicate. Navigation reads in Where are not supported (no join is generated); reference navigations are supported in computed SET right-hand values.");

    // Throw-only walk: a collection hop anywhere in the chain (e.g. x.Order.Customers)
    // gets the collection diagnostic; otherwise the first reference hop is named.
    // Supported predicates never reach here, so this costs nothing on the hot path.
    private static NotSupportedException CreateNavigationInPredicateException(
        IEntityType entityType, IReadOnlyList<System.Reflection.MemberInfo> chain, MemberResolution resolution)
    {
        ITypeBase current = entityType;
        INavigation? reference = null;
        foreach (var member in chain)
        {
            MemberResolution hop;
            try
            {
                hop = current is IEntityType currentEntity
                    ? EntityMemberResolver.Resolve(currentEntity, member)
                    : EntityMemberResolver.Resolve((IComplexType)current, member);
            }
            catch (InvalidOperationException)
            {
                break;
            }

            if (hop.Kind == MemberResolutionKind.CollectionNavigation)
            {
                return NavigationNotSupportedInPredicate($"{current.DisplayName()}.{member.Name}", isCollection: true);
            }

            if (hop.Kind == MemberResolutionKind.ReferenceNavigation)
            {
                reference ??= hop.Navigation;
                current = hop.Navigation!.TargetEntityType;
            }
            else if (hop.Kind == MemberResolutionKind.ComplexMember)
            {
                current = hop.NextType!;
            }
            else
            {
                break;
            }
        }

        var navigation = reference ?? resolution.Navigation!;
        return NavigationNotSupportedInPredicate(
            $"{navigation.DeclaringEntityType.DisplayName()}.{navigation.Name}",
            isCollection: reference is null && resolution.Kind == MemberResolutionKind.CollectionNavigation);
    }

    private static object? Evaluate(Expression expression)
        => ExpressionEvaluatorCache.Evaluate(expression);

    // Shared with EntityRowMatchPlan so the expression->operator mapping has one definition.
    internal static SqlBinaryOperator ToOperator(ExpressionType type) => type switch
    {
        ExpressionType.Equal => SqlBinaryOperator.Equal,
        ExpressionType.NotEqual => SqlBinaryOperator.NotEqual,
        ExpressionType.LessThan => SqlBinaryOperator.LessThan,
        ExpressionType.LessThanOrEqual => SqlBinaryOperator.LessThanOrEqual,
        ExpressionType.GreaterThan => SqlBinaryOperator.GreaterThan,
        ExpressionType.GreaterThanOrEqual => SqlBinaryOperator.GreaterThanOrEqual,
        _ => throw new NotSupportedException($"Operator '{type}' is not supported.")
    };
}
