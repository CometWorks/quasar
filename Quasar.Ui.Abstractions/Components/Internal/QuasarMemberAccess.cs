using System.Collections.Concurrent;
using System.ComponentModel.DataAnnotations;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;

namespace Quasar.Ui.Components;

/// <summary>
/// What a column or field knows about one property of a row, worked out once from an expression such as
/// <c language="text">r => r.Name</c>: its key, a heading, a reader that tolerates a missing parent object.
/// </summary>
/// <typeparam name="T">Row type.</typeparam>
internal sealed class QuasarMemberAccess<T>(string name, string title, Func<T, object?> get, Type valueType)
{
    /// <summary>The property path, for example <c language="text">Owner.Name</c>. It is the column's key.</summary>
    public string Name { get; } = name;

    /// <summary>A heading taken from <see cref="DisplayAttribute"/>, or the property name split into words.</summary>
    public string Title { get; } = title;

    /// <summary>Reads the property. A missing parent object gives null instead of an exception.</summary>
    public Func<T, object?> Get { get; } = get;

    /// <summary>The type of the property, without <c language="text">Nullable</c>.</summary>
    public Type ValueType { get; } = valueType;
}

/// <summary>Builds <see cref="QuasarMemberAccess{T}"/> from property expressions and turns values into text.</summary>
internal static class QuasarMember
{
    // Expressions are built again on every render of the page, so the work is kept by row type and property path.
    // The number of different properties in an application is small; the cache is cleared if it ever gets large.
    private const int CacheLimit = 2000;
    private static readonly ConcurrentDictionary<(Type Row, string Path), object> Cache = new();

    /// <summary>Finds or builds the access for a property expression.</summary>
    /// <typeparam name="T">Row type.</typeparam>
    /// <param name="property">An expression that is a chain of properties, such as <c language="text">r => r.Owner.Name</c>.</param>
    public static QuasarMemberAccess<T> Of<T>(System.Linq.Expressions.Expression<Func<T, object?>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        var members = Chain(property);
        if (members is null)
            throw new ArgumentException("A column Property must be a property of the row, such as r => r.Name or r => r.Owner.Name. Use CellText for anything else.", nameof(property));

        var path = string.Join('.', members.Select(member => member.Name));
        if (Cache.TryGetValue((typeof(T), path), out var known))
            return (QuasarMemberAccess<T>)known;

        // Count takes every lock of the dictionary, so it is read only when something has to be added.
        if (Cache.Count > CacheLimit)
            Cache.Clear();

        return (QuasarMemberAccess<T>)Cache.GetOrAdd((typeof(T), path), static (key, chain) => Build<T>(key.Path, chain), members);
    }

    /// <summary>The text a value shows as: empty for null, formatted with <paramref name="format"/> when it supports one.</summary>
    /// <param name="value">The value to show.</param>
    /// <param name="format">A format string, or null.</param>
    public static string Text(object? value, string? format) => value switch
    {
        null => string.Empty,
        IFormattable formattable => formattable.ToString(format, CultureInfo.CurrentCulture),
        _ => value.ToString() ?? string.Empty,
    };

    /// <summary>
    /// The text of a cell: as <see cref="Text"/>, except that a format the value's type does not accept (a date's
    /// <c language="text">Q</c>, say) shows the value without a format, and does not throw while the table draws.
    /// </summary>
    /// <param name="value">The value to show.</param>
    /// <param name="format">A format string, or null.</param>
    public static string CellText(object? value, string? format)
    {
        try
        {
            return Text(value, format);
        }
        catch (FormatException)
        {
            return Text(value, null);
        }
    }

    // The members from the row down to the value, or null when the expression is anything else.
    private static List<MemberInfo>? Chain(LambdaExpression property)
    {
        var body = property.Body;
        while (body is UnaryExpression { NodeType: ExpressionType.Convert or ExpressionType.ConvertChecked } unary)
            body = unary.Operand;

        var members = new List<MemberInfo>();
        while (body is MemberExpression member)
        {
            members.Add(member.Member);
            body = member.Expression!;
        }

        if (body != property.Parameters[0] || members.Count == 0)
            return null;

        members.Reverse();
        return members;
    }

    private static QuasarMemberAccess<T> Build<T>(string path, List<MemberInfo> members)
    {
        var row = Expression.Parameter(typeof(T), "row");
        var done = Expression.Label(typeof(object));
        var variables = new List<ParameterExpression>();
        var steps = new List<Expression>();
        Expression current = row;
        for (var index = 0; index < members.Count; index++)
        {
            var access = Expression.MakeMemberAccess(current, members[index]);
            if (index == members.Count - 1)
            {
                steps.Add(Expression.Return(done, Expression.Convert(access, typeof(object))));
                break;
            }

            // A parent that is null ends the chain with null instead of throwing.
            var step = Expression.Variable(access.Type);
            variables.Add(step);
            steps.Add(Expression.Assign(step, access));
            if (!access.Type.IsValueType)
                steps.Add(Expression.IfThen(Expression.Equal(step, Expression.Constant(null, access.Type)), Expression.Return(done, Expression.Constant(null, typeof(object)))));
            else if (Nullable.GetUnderlyingType(access.Type) is not null)
            {
                // A nullable value with nothing in it ends the chain with null too, so r => r.LastSeen!.Value.Year gives an
                // empty cell and not an InvalidOperationException from .Value.
                steps.Add(Expression.IfThen(Expression.Not(Expression.Property(step, "HasValue")), Expression.Return(done, Expression.Constant(null, typeof(object)))));
            }
            current = step;
        }

        steps.Add(Expression.Label(done, Expression.Constant(null, typeof(object))));
        var get = Expression.Lambda<Func<T, object?>>(Expression.Block(typeof(object), variables, steps), row).Compile();

        // The chain tolerates a null parent; the root row itself is checked here, so a null row shows an empty cell too.
        Func<T, object?> reader = typeof(T).IsValueType ? get : item => item is null ? null : get(item);
        return new QuasarMemberAccess<T>(path, TitleOf(members[^1]), reader, ValueTypeOf(members[^1]));
    }

    private static Type ValueTypeOf(MemberInfo member)
    {
        var type = member switch
        {
            PropertyInfo property => property.PropertyType,
            FieldInfo field => field.FieldType,
            _ => typeof(object),
        };
        return Nullable.GetUnderlyingType(type) ?? type;
    }

    private static string TitleOf(MemberInfo member) =>
        member.GetCustomAttribute<DisplayAttribute>()?.GetName() is { Length: > 0 } display ? display : Words(member.Name);

    // "RegionName" becomes "Region Name", "CPULoad" becomes "CPU Load", "IPv4Address" becomes "IPv4 Address" and "URLs" stays "URLs".
    private static string Words(string name)
    {
        var text = new StringBuilder(name.Length + 4);
        for (var index = 0; index < name.Length; index++)
        {
            var letter = name[index];
            if (index > 0 && char.IsUpper(letter) && StartsWord(name, index))
                text.Append(' ');

            text.Append(letter);
        }

        return text.ToString();
    }

    // An upper-case letter starts a new word after a lower-case letter, after a digit when a lower-case letter follows it
    // ("IPv4Address"), and at the last capital of a run of capitals when a word follows it ("CPULoad"), unless that word is only
    // the plural "s" ("URLs") or the "v" of "IPv4", which belong to the capitals before them.
    private static bool StartsWord(string name, int index)
    {
        var previous = name[index - 1];
        if (char.IsLower(previous))
            return true;

        var lowerFollows = index + 1 < name.Length && char.IsLower(name[index + 1]);
        if (!lowerFollows)
            return false;

        if (char.IsDigit(previous))
            return true;

        return char.IsUpper(previous) && !IsPluralOrVersionLetter(name, index + 1);
    }

    // True when the lower-case run that starts at the position is one "s" at the end of the name or before a capital, or one "v"
    // before a digit.
    private static bool IsPluralOrVersionLetter(string name, int position)
    {
        var atEnd = position + 1 >= name.Length;
        var after = atEnd ? ' ' : name[position + 1];
        return name[position] switch
        {
            's' => atEnd || char.IsUpper(after),
            'v' => !atEnd && char.IsDigit(after),
            _ => false,
        };
    }
}
