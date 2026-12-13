using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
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
            UnaryExpression { NodeType: ExpressionType.Negate or ExpressionType.NegateChecked } negate =>
                new SqlUnaryNode(SqlUnaryOperator.Negate, Translate(negate.Operand, entityType, entityParameter)),
            UnaryExpression { NodeType: ExpressionType.UnaryPlus } plus =>
                Translate(plus.Operand, entityType, entityParameter),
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
        var inner = Translate(convert.Operand, entityType, entityParameter);
        return AsCast(inner, convert);
    }

    // Wraps an operand in a cast node unless EF probed no cast for it:
    // int->int and enum->underlying are no-ops (the direct-column
    // ConvertedInTree marking is preserved for comparison conversion), and
    // parameter operands fold by evaluating the whole Convert expression.
    private static SqlNode AsCast(SqlNode inner, UnaryExpression convert)
    {
        if (inner is SqlParameterNode)
        {
            try
            {
                return new SqlParameterNode(Evaluate(convert));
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

    private static SqlNode UnwrapCast(SqlNode node)
        => node is SqlCastNode cast ? cast.Inner : node;

    // Comparison parameter under a cast: values already in the cast-target
    // domain pass through; values in the terminal domain convert through
    // the terminal property (JSON-aware for JSON terminals).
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

    private static SqlNode TranslateBinary(BinaryExpression node, IEntityType entityType, ParameterExpression entityParameter)
    {
        var left = Translate(node.Left, entityType, entityParameter);
        var right = Translate(node.Right, entityType, entityParameter);

        switch (node.NodeType)
        {
            case ExpressionType.Equal:
            case ExpressionType.NotEqual:
                var isNotEqual = node.NodeType == ExpressionType.NotEqual;

                if (UnwrapCast(left) is SqlColumnNode leftColumn && right is SqlParameterNode rightParam)
                {
                    if (rightParam.Value is null)
                    {
                        return left is SqlCastNode
                            ? SqlNullCheckNode.ForOperand(left, isNotNull: isNotEqual)
                            : new SqlNullCheckNode(leftColumn.Property, isNotNull: isNotEqual);
                    }

                    var convertedValue = left is SqlCastNode leftCastNode
                        ? ConvertCastParameter(leftCastNode, leftColumn.Property, rightParam.Value)
                        : leftColumn.ConvertedInTree
                            ? rightParam.Value
                            : ModelBinder.ConvertToProvider(leftColumn.Property, rightParam.Value);

                    return new SqlBinaryNode(
                        ToOperator(node.NodeType),
                        left,
                        new SqlParameterNode(convertedValue));
                }

                if (UnwrapCast(right) is SqlColumnNode rightColumn && left is SqlParameterNode leftParam)
                {
                    if (leftParam.Value is null)
                    {
                        return right is SqlCastNode
                            ? SqlNullCheckNode.ForOperand(right, isNotNull: isNotEqual)
                            : new SqlNullCheckNode(rightColumn.Property, isNotNull: isNotEqual);
                    }

                    var convertedValue = right is SqlCastNode rightCastNode
                        ? ConvertCastParameter(rightCastNode, rightColumn.Property, leftParam.Value)
                        : rightColumn.ConvertedInTree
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
                if (UnwrapCast(left) is SqlJsonValueNode jsonLeft && right is SqlParameterNode jsonRightParam && jsonRightParam.Value is null)
                {
                    return left is SqlCastNode
                        ? SqlNullCheckNode.ForOperand(left, isNotNull: isNotEqual)
                        : SqlNullCheckNode.Json(jsonLeft, isNotNull: isNotEqual);
                }

                if (UnwrapCast(right) is SqlJsonValueNode jsonRight && left is SqlParameterNode jsonLeftParam && jsonLeftParam.Value is null)
                {
                    return right is SqlCastNode
                        ? SqlNullCheckNode.ForOperand(right, isNotNull: isNotEqual)
                        : SqlNullCheckNode.Json(jsonRight, isNotNull: isNotEqual);
                }

                // Non-null JSON comparisons convert the parameter through the terminal
                // scalar's converter, exactly like the column branches above: the stored
                // JSON representation is the provider value (enum-as-string: "Shipped").
                if (UnwrapCast(left) is SqlJsonValueNode jsonLeftCmp && right is SqlParameterNode jsonRightCmpParam && jsonRightCmpParam.Value is not null)
                {
                    right = new SqlParameterNode(left is SqlCastNode leftCastJson
                        ? ConvertCastParameter(leftCastJson, jsonLeftCmp.ScalarProperty, jsonRightCmpParam.Value)
                        : ModelBinder.ConvertJsonComparisonParameter(jsonLeftCmp.ScalarProperty, jsonRightCmpParam.Value));
                }
                else if (UnwrapCast(right) is SqlJsonValueNode jsonRightCmp && left is SqlParameterNode jsonLeftCmpParam && jsonLeftCmpParam.Value is not null)
                {
                    left = new SqlParameterNode(right is SqlCastNode rightCastJson
                        ? ConvertCastParameter(rightCastJson, jsonRightCmp.ScalarProperty, jsonLeftCmpParam.Value)
                        : ModelBinder.ConvertJsonComparisonParameter(jsonRightCmp.ScalarProperty, jsonLeftCmpParam.Value));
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

            case ExpressionType.Coalesce:
                return new SqlCoalesceNode(left, right);

            case ExpressionType.Add or ExpressionType.AddChecked
                or ExpressionType.Subtract or ExpressionType.SubtractChecked
                or ExpressionType.Multiply or ExpressionType.MultiplyChecked
                or ExpressionType.Divide
                or ExpressionType.Modulo:
                // Value-converter for arithmetic, mirroring the SET translator: a
                // Convert-wrapped direct column carries its value in domain form.
                if (left is SqlColumnNode leftColumnA && leftColumnA.ConvertedInTree && right is SqlParameterNode rightParamA && rightParamA.Value is not null
                    && leftColumnA.Property.ClrType.IsInstanceOfType(rightParamA.Value))
                {
                    right = new SqlParameterNode(ModelBinder.ConvertToProvider(leftColumnA.Property, rightParamA.Value));
                }
                else if (right is SqlColumnNode rightColumnA && rightColumnA.ConvertedInTree && left is SqlParameterNode leftParamA && leftParamA.Value is not null
                         && rightColumnA.Property.ClrType.IsInstanceOfType(leftParamA.Value))
                {
                    left = new SqlParameterNode(ModelBinder.ConvertToProvider(rightColumnA.Property, leftParamA.Value));
                }

                return new SqlBinaryNode(ToArithmeticOperator(node.NodeType), left, right);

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

        // String Length: x.Name.Length -> LEN(x.Name); the inner operand goes
        // through general Translate, so direct, flattened, JSON, and composed
        // (method-call) receivers all resolve the same way comparisons do.
        if (member.Member.Name == "Length" && member.Member.DeclaringType == typeof(string) && member.Expression is not null
            && ReferencesEntity(member.Expression, entityParameter))
        {
            var inner = Translate(member.Expression, entityType, entityParameter);
            return new SqlMethodCallNode("LEN", [inner]);
        }

        // Date/time parts: x.CreatedAt.Year, x.Contact.Created.Year, ... The
        // inner operand goes through general Translate, so direct, flattened,
        // and JSON operands (and compositions) resolve uniformly. Remaining
        // TimeSpan members EF does not translate anywhere probed throw here.
        if (member.Expression is not null && ReferencesEntity(member.Expression, entityParameter)
            && EntityMemberResolver.TryParseDatePart(member.Member, out var datePart))
        {
            var dateInner = Translate(member.Expression, entityType, entityParameter);
            return new SqlDatePartNode(datePart, dateInner);
        }

        if (member.Member.DeclaringType == typeof(TimeSpan) && member.Expression is not null
            && ReferencesEntity(member.Expression, entityParameter))
        {
            throw new NotSupportedException(
                $"TimeSpan member '{member.Member.Name}' is not supported in predicates; EF Core does not translate it for this operation.");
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

        if (member.Expression is null or ConstantExpression or MemberExpression or UnaryExpression)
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
            if (call.Object is not null && TryResolveHelperOperand(call.Object, entityType, entityParameter) is { } resolved)
            {
                switch (call.Method.Name)
                {
                    case "Contains" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.Contains with null pattern is not supported. Use == null check.");
                        return new SqlLikeNode(resolved.Operand, resolved.Terminal, pattern, SqlLikeKind.Contains);
                    }
                    case "StartsWith" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.StartsWith with null pattern is not supported.");
                        return new SqlLikeNode(resolved.Operand, resolved.Terminal, pattern, SqlLikeKind.StartsWith);
                    }
                    case "EndsWith" when call.Arguments.Count == 1:
                    {
                        var pattern = Evaluate(call.Arguments[0]) as string;
                        if (pattern is null) throw new NotSupportedException("string.EndsWith with null pattern is not supported.");
                        return new SqlLikeNode(resolved.Operand, resolved.Terminal, pattern, SqlLikeKind.EndsWith);
                    }
                    case "Equals" when call.Arguments.Count == 1:
                    {
                        var value = Evaluate(call.Arguments[0]);
                        if (value is null)
                        {
                            return SqlNullCheckNode.ForOperand(resolved.Operand, isNotNull: false);
                        }

                        var converted = ConvertHelperParameter(resolved.Operand, resolved.Terminal, value, resolved.ResultType);
                        return new SqlBinaryNode(SqlBinaryOperator.Equal, resolved.Operand, new SqlParameterNode(converted));
                    }
                }
            }

            // static string.IsNullOrEmpty / IsNullOrWhiteSpace
            if (call.Method.IsStatic && call.Object is null && call.Arguments.Count == 1
                && TryResolveHelperOperand(call.Arguments[0], entityType, entityParameter) is { } resolvedNull)
            {
                switch (call.Method.Name)
                {
                    case "IsNullOrEmpty":
                        return new SqlBinaryNode(SqlBinaryOperator.Or, SqlNullCheckNode.ForOperand(resolvedNull.Operand, isNotNull: false), new SqlBinaryNode(SqlBinaryOperator.Equal, resolvedNull.Operand, new SqlParameterNode(""))) ;
                    case "IsNullOrWhiteSpace":
                        // (operand IS NULL OR LTRIM(RTRIM(operand)) = '')
                        var trimmed = new SqlMethodCallNode("TRIM", [resolvedNull.Operand]);
                        return new SqlBinaryNode(SqlBinaryOperator.Or, SqlNullCheckNode.ForOperand(resolvedNull.Operand, isNotNull: false), new SqlBinaryNode(SqlBinaryOperator.Equal, trimmed, new SqlParameterNode("")));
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
                if (TryResolveHelperOperand(matchArg, entityType, entityParameter) is { } resolved)
                {
                    var pattern = Evaluate(patternArg) as string ?? throw new NotSupportedException("EF.Functions.Like pattern must be a constant string.");
                    return new SqlLikeNode(resolved.Operand, resolved.Terminal, pattern, SqlLikeKind.Like);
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
                if (!ReferencesEntity(collectionExpr, entityParameter) && ReferencesEntity(itemExpr, entityParameter) && TryResolveHelperOperand(itemExpr, entityType, entityParameter) is { } resolved)
                {
                    var collection = Evaluate(collectionExpr) as System.Collections.IEnumerable;
                    if (collection is null) throw new NotSupportedException("Contains collection is null.");
                    var values = new List<object?>();
                    foreach (var v in collection) values.Add(ConvertHelperParameter(resolved.Operand, resolved.Terminal, v, resolved.ResultType));
                    return new SqlInNode(resolved.Operand, resolved.Terminal, resolved.ResultType, values);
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
                if (!ReferencesEntity(sourceExpr, entityParameter) && ReferencesEntity(itemExpr, entityParameter) && TryResolveHelperOperand(itemExpr, entityType, entityParameter) is { } resolved)
                {
                    var collection = Evaluate(sourceExpr) as System.Collections.IEnumerable;
                    if (collection is null) throw new NotSupportedException("Contains source is null.");
                    var values = new List<object?>();
                    foreach (var v in collection) values.Add(ConvertHelperParameter(resolved.Operand, resolved.Terminal, v, resolved.ResultType));
                    return new SqlInNode(resolved.Operand, resolved.Terminal, resolved.ResultType, values);
                }
            }
        }

        // String transforms (mirror SET translator): receivers/arguments go
        // through general Translate, so composed operands compose.
        if (call.Method.DeclaringType == typeof(string) && call.Object is not null)
        {
            switch (call.Method.Name)
            {
                case "ToUpper" when call.Arguments.Count == 0:
                    return new SqlMethodCallNode("UPPER", [Translate(call.Object, entityType, entityParameter)]);
                case "ToLower" when call.Arguments.Count == 0:
                    return new SqlMethodCallNode("LOWER", [Translate(call.Object, entityType, entityParameter)]);
                case "Trim" when call.Arguments.Count == 0:
                    return new SqlMethodCallNode("TRIM", [Translate(call.Object, entityType, entityParameter)]);
                case "TrimStart" when call.Arguments.Count == 0:
                    return new SqlMethodCallNode("LTRIM", [Translate(call.Object, entityType, entityParameter)]);
                case "TrimEnd" when call.Arguments.Count == 0:
                    return new SqlMethodCallNode("RTRIM", [Translate(call.Object, entityType, entityParameter)]);
                case "Substring" when call.Arguments.Count == 1 || call.Arguments.Count == 2:
                {
                    var target = Translate(call.Object, entityType, entityParameter);
                    var start = AddOne(Translate(call.Arguments[0], entityType, entityParameter));
                    if (call.Arguments.Count == 1)
                    {
                        return new SqlMethodCallNode("SUBSTRING", [target, start, new SqlMethodCallNode("LEN", [target])]);
                    }

                    return new SqlMethodCallNode("SUBSTRING", [target, start, Translate(call.Arguments[1], entityType, entityParameter)]);
                }
                case "Replace" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("REPLACE", [
                        Translate(call.Object, entityType, entityParameter),
                        Translate(call.Arguments[0], entityType, entityParameter),
                        Translate(call.Arguments[1], entityType, entityParameter)]);
            }
        }

        if (call.Method.DeclaringType == typeof(string) && call.Method.IsStatic && call.Method.Name == "Concat")
        {
            var concatArgs = new List<SqlNode>(call.Arguments.Count);
            for (var i = 0; i < call.Arguments.Count; i++)
            {
                concatArgs.Add(Translate(call.Arguments[i], entityType, entityParameter));
            }

            return new SqlMethodCallNode("CONCAT", concatArgs);
        }

        // Math methods (mirror SET translator).
        if (call.Method.DeclaringType == typeof(Math) || call.Method.DeclaringType == typeof(MathF))
        {
            switch (call.Method.Name)
            {
                case "Abs" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ABS", [Translate(call.Arguments[0], entityType, entityParameter)]);
                case "Ceiling" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("CEILING", [Translate(call.Arguments[0], entityType, entityParameter)]);
                case "Floor" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("FLOOR", [Translate(call.Arguments[0], entityType, entityParameter)]);
                case "Round" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ROUND", [Translate(call.Arguments[0], entityType, entityParameter), new SqlParameterNode(0)]);
                case "Round" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("ROUND", [Translate(call.Arguments[0], entityType, entityParameter), Translate(call.Arguments[1], entityType, entityParameter)]);
                case "Truncate" when call.Arguments.Count == 1:
                    return new SqlMethodCallNode("ROUND", [Translate(call.Arguments[0], entityType, entityParameter), new SqlParameterNode(0), new SqlParameterNode(1)]);
                case "Min" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("LEAST", [Translate(call.Arguments[0], entityType, entityParameter), Translate(call.Arguments[1], entityType, entityParameter)]);
                case "Max" when call.Arguments.Count == 2:
                    return new SqlMethodCallNode("GREATEST", [Translate(call.Arguments[0], entityType, entityParameter), Translate(call.Arguments[1], entityType, entityParameter)]);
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
    // argument, EF.Functions.Like match, or collection.Contains item) by
    // translating it with the general predicate translator: direct columns,
    // flattened members, JSON scalars, and composed value expressions all
    // resolve the same way comparisons resolve them (closure). Returns null
    // for non-entity-rooted operands so callers fall through to the existing
    // unsupported-method diagnostic. Navigation and whole-container operands
    // surface Translate's named diagnostics.
    private static (SqlNode Operand, IProperty? Terminal, Type ResultType)? TryResolveHelperOperand(
        Expression? expression, IEntityType entityType, ParameterExpression entityParameter)
    {
        // Unwrap only same-underlying converts (nullable lifts/no-ops, e.g.
        // the MemoryExtensions span element lift): real casts survive as
        // SqlCastNode so result type and emission stay faithful.
        while (expression is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } convert
            && (convert.Type == typeof(object)
                || (Nullable.GetUnderlyingType(convert.Type) ?? convert.Type)
                    == (Nullable.GetUnderlyingType(convert.Operand.Type) ?? convert.Operand.Type)))
        {
            expression = convert.Operand;
        }

        if (expression is null || !ReferencesEntity(expression, entityParameter))
        {
            return null;
        }

        var operand = Translate(expression, entityType, entityParameter);
        var resultType = operand is SqlCastNode castNode
            ? castNode.TargetType
            : (Nullable.GetUnderlyingType(expression.Type) ?? expression.Type);
        return (operand, SqlOperand.TerminalProperty(operand), resultType);
    }

    // Parameter conversion for helper operands, keyed on result-vs-terminal
    // type match: a computed operand (e.g. a date part over a DateTime
    // terminal) carries values already in the result domain, so converting
    // through the terminal property would corrupt them. JSON terminals
    // (identified by their container column) convert through the JSON
    // comparison helper, exactly like JSON comparisons.
    private static object? ConvertHelperParameter(SqlNode operand, IProperty? terminal, object? value, Type resultType)
    {
        if (value is null || terminal is null)
        {
            return value;
        }

        var resultClr = Nullable.GetUnderlyingType(resultType) ?? resultType;
        var terminalClr = Nullable.GetUnderlyingType(terminal.ClrType) ?? terminal.ClrType;
        if (resultClr != terminalClr)
        {
            return value;
        }

        return terminal.DeclaringType.GetContainerColumnName() is not null
            ? ModelBinder.ConvertJsonComparisonParameter(terminal, value)
            : ModelBinder.ConvertToProvider(terminal, value);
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

    private static SqlNode AddOne(SqlNode node)
        => node switch
        {
            SqlParameterNode p when p.Value is int i => new SqlParameterNode(i + 1),
            SqlParameterNode p when p.Value is long l => new SqlParameterNode(l + 1),
            _ => new SqlBinaryNode(SqlBinaryOperator.Add, node, new SqlParameterNode(1))
        };

    private static SqlBinaryOperator ToArithmeticOperator(ExpressionType type) => type switch
    {
        ExpressionType.Add or ExpressionType.AddChecked => SqlBinaryOperator.Add,
        ExpressionType.Subtract or ExpressionType.SubtractChecked => SqlBinaryOperator.Subtract,
        ExpressionType.Multiply or ExpressionType.MultiplyChecked => SqlBinaryOperator.Multiply,
        ExpressionType.Divide => SqlBinaryOperator.Divide,
        ExpressionType.Modulo => SqlBinaryOperator.Modulo,
        _ => throw new NotSupportedException($"Operator '{type}' is not supported.")
    };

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
