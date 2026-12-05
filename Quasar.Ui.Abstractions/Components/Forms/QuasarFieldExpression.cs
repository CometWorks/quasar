using System.Linq.Expressions;
using System.Reflection;

namespace Quasar.Ui.Components;

/// <summary>
/// Reads the model object and the member name out of a bound expression such as <c language="text">() =&gt; model.Name</c>
/// without compiling it. <c language="csharp">FieldIdentifier.Create</c> compiles a lambda when the model is not a captured constant, and a
/// field asks on every parameter set which property it edits, so the common shapes are read here by walking the tree.
/// </summary>
internal static class QuasarFieldExpression
{
    // Longest chain of members walked (a.b.c.d ...); a longer one is left to the framework.
    private const int MaxDepth = 8;

    /// <summary>
    /// Returns true when the expression is a member of a model that is a constant (a captured variable) or a chain of fields and
    /// properties starting at one, the shapes <c language="razor">@bind-Value="model.Name"</c> and <c language="razor">@bind-Value="_model.Name"</c> produce. The
    /// answer is the same one <c language="csharp">FieldIdentifier.Create</c> gives. It returns false for any other shape or when reading a
    /// member throws, and the caller then asks the framework.
    /// </summary>
    internal static bool TryRead(LambdaExpression expression, out object? model, out string? name)
    {
        model = null;
        name = null;

        var body = expression.Body;

        // The framework unwraps one conversion to object, and nothing else.
        if (body is UnaryExpression { NodeType: ExpressionType.Convert } conversion && conversion.Type == typeof(object))
            body = conversion.Operand;

        if (body is not MemberExpression { Expression: { } owner } member)
            return false;

        try
        {
            if (!TryEvaluate(owner, MaxDepth, out var target) || target is null)
                return false;

            model = target;
            name = member.Member.Name;
            return true;
        }
        catch (Exception ex) when (ex is TargetInvocationException or TargetException or MemberAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            // A getter that throws, or a member that cannot be read this way: the framework's own path decides.
            model = null;
            name = null;
            return false;
        }
    }

    private static bool TryEvaluate(Expression expression, int depth, out object? value)
    {
        value = null;
        switch (expression)
        {
            case ConstantExpression constant:
                value = constant.Value;
                return true;

            case MemberExpression { Expression: { } inner } member when depth > 0:
                if (!TryEvaluate(inner, depth - 1, out var holder) || holder is null)
                    return false;

                switch (member.Member)
                {
                    case FieldInfo field:
                        value = field.GetValue(holder);
                        return true;
                    case PropertyInfo { CanRead: true } property when property.GetIndexParameters().Length == 0:
                        value = property.GetValue(holder);
                        return true;
                    default:
                        return false;
                }

            default:
                return false;
        }
    }
}
