using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>
/// Pins the public surface of <c>Quasar.Ui.Abstractions</c>. Plugins compile
/// against it, so a renamed parameter or a removed type has to show up in review.
/// After an intended change, run the test with <c>QUASAR_UPDATE_API=1</c>: it
/// rewrites <c>PublicApi.approved.txt</c> and then fails on purpose, so an update
/// run can never be mistaken for a passing one. Review the difference, then run
/// the test again without the variable. To look at the whole current surface
/// without touching the approved file, set <c>QUASAR_API_OUT</c> to a file path:
/// the test writes the surface there and compares as usual.
/// </summary>
/// <remarks>
/// Each line records what a compiled plugin depends on, so a change that breaks a plugin changes a line: type kind and
/// modifiers, base type, the interfaces a type adds, generic constraints and variance; for members their visibility
/// (public or protected), <c>static</c>, <c>abstract</c>/<c>virtual</c>/<c>override</c>, the accessors of a property
/// and whether a setter is <c>init</c>, <c>required</c>, parameter passing (<c>ref</c>, <c>out</c>, <c>in</c>,
/// <c>ref readonly</c>, <c>params</c>, <c>this</c>) and default values, constant values, operators, and enum values;
/// for component parameters the <c>[Parameter]</c> marker with <c>CaptureUnmatchedValues</c>, the cascading name and
/// <c>[EditorRequired]</c>.
/// Nullable annotations are not recorded: changing them gives warnings, not a broken plugin.
/// </remarks>
public sealed class QuasarPublicApiTests
{
    [Fact]
    public async Task PublicSurfaceMatchesTheApprovedSnapshot()
    {
        var actual = Describe(typeof(QuasarButton).Assembly);
        var path = Path.Combine(FindRepositoryRoot(), "Quasar.Tests", "Ui", "PublicApi.approved.txt");

        if (Environment.GetEnvironmentVariable("QUASAR_API_OUT") is { Length: > 0 } outPath)
            await WriteAtomicallyAsync(outPath, actual);

        if (Environment.GetEnvironmentVariable("QUASAR_UPDATE_API") == "1")
        {
            await WriteAtomicallyAsync(path, actual);
            Assert.Fail("PublicApi.approved.txt was rewritten. Review the change, then run the test again without QUASAR_UPDATE_API.");
        }

        var expected = (await File.ReadAllTextAsync(path)).ReplaceLineEndings("\n");
        var current = actual.ReplaceLineEndings("\n");
        if (expected == current)
            return;

        Assert.Fail(
            "The public API of Quasar.Ui.Abstractions changed. Run the test with QUASAR_UPDATE_API=1 to update "
            + "Quasar.Tests/Ui/PublicApi.approved.txt after reviewing it.\n" + Difference(expected, current));
    }

    // Writes beside the file and moves it into place, so a crash cannot leave it half written.
    private static async Task WriteAtomicallyAsync(string path, string text)
    {
        var staging = path + ".new";
        await File.WriteAllBytesAsync(staging, Encoding.UTF8.GetBytes(text));
        File.Move(staging, path, overwrite: true);
    }

    /// <summary>
    /// Says what changed, member lines named with their type. Lines are compared as counted lists, not as sets, so a
    /// line that was duplicated or dropped once is listed; when only the order changed, the first moved line is named.
    /// </summary>
    internal static string Difference(string expected, string current)
    {
        var expectedLines = Qualify(expected.Split('\n'));
        var currentLines = Qualify(current.Split('\n'));
        var removed = Subtract(expectedLines, currentLines).Take(15).ToList();
        var added = Subtract(currentLines, expectedLines).Take(15).ToList();

        var first = 0;
        while (first < expectedLines.Count && first < currentLines.Count
               && string.Equals(expectedLines[first], currentLines[first], StringComparison.Ordinal))
            first++;

        var expectedAt = first < expectedLines.Count ? expectedLines[first] : "(end of file)";
        var currentAt = first < currentLines.Count ? currentLines[first] : "(end of file)";
        return "Removed:\n  " + string.Join("\n  ", removed)
            + "\nAdded:\n  " + string.Join("\n  ", added)
            + $"\nFirst difference at line {(first + 1).ToString(CultureInfo.InvariantCulture)}:\n  approved: {expectedAt}\n  current:  {currentAt}";
    }

    // A member line on its own ("  Boolean Dense { get; set; }") does not say which type it belongs to.
    private static List<string> Qualify(string[] lines)
    {
        var qualified = new List<string>(lines.Length);
        var owner = string.Empty;
        foreach (var line in lines)
        {
            if (line.StartsWith("  ", StringComparison.Ordinal))
            {
                qualified.Add(owner + " ::" + line[1..]);
            }
            else
            {
                owner = line;
                qualified.Add(line);
            }
        }

        return qualified;
    }

    private static IEnumerable<string> Subtract(List<string> from, List<string> minus)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var line in minus)
            counts[line] = counts.GetValueOrDefault(line) + 1;

        foreach (var line in from)
        {
            if (counts.TryGetValue(line, out var count) && count > 0)
                counts[line] = count - 1;
            else
                yield return line;
        }
    }

    private static string Describe(Assembly assembly)
    {
        var text = new StringBuilder();
        var types = assembly.GetExportedTypes()
            .Where(type => type.Name != "_Imports")
            .OrderBy(type => type.FullName, StringComparer.Ordinal);
        foreach (var type in types)
            text.Append(DescribeType(type));

        return text.ToString();
    }

    /// <summary>The lines of one type: its header line, then one line for each member a plugin can use.</summary>
    internal static string DescribeType(Type type)
    {
        var text = new StringBuilder();
        text.AppendLine(DescribeHeader(type));

        if (type.IsEnum)
        {
            // The value is compiled into a plugin, so a reordered or renumbered member is a breaking change.
            foreach (var name in Enum.GetNames(type))
            {
                var value = type.GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetRawConstantValue();
                text.Append("  ").Append(name).Append(" = ").AppendLine(Convert.ToString(value, CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        var members = type.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance
                | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(IsPartOfTheApi)
            .Select(member => "  " + DescribeMember(member))
            .Order(StringComparer.Ordinal);
        foreach (var member in members)
            text.AppendLine(member);

        return text.ToString();
    }

    private static string DescribeHeader(Type type)
    {
        var text = new StringBuilder();
        if (type.IsEnum && type.IsDefined(typeof(FlagsAttribute), inherit: false))
            text.Append("[Flags] ");
        if (type is { IsClass: true, IsAbstract: true, IsSealed: false })
            text.Append("abstract ");
        else if (type is { IsClass: true, IsSealed: true, IsAbstract: false })
            text.Append("sealed ");
        else if (type is { IsClass: true, IsSealed: true, IsAbstract: true })
            text.Append("static ");
        if (type is { IsValueType: true, IsEnum: false })
        {
            if (HasAttribute(type, "System.Runtime.CompilerServices.IsReadOnlyAttribute"))
                text.Append("readonly ");
            if (type.IsByRefLike)
                text.Append("ref ");
        }

        text.Append(KindOf(type)).Append(' ').Append(type.FullName);
        if (type.IsGenericTypeDefinition)
            text.Append(GenericParameters(type.GetGenericArguments()));

        var bases = new List<string>();
        if (type.IsEnum)
        {
            var underlying = Enum.GetUnderlyingType(type);
            if (underlying != typeof(int))
                bases.Add(underlying.Name);
        }
        else
        {
            if (type.IsClass && type.BaseType is { } baseType && baseType != typeof(object))
                bases.Add(TypeName(baseType));

            // The interfaces this type adds to its base type's; dropping IDisposable, for example, breaks a plugin's using.
            var inherited = type.BaseType?.GetInterfaces() ?? [];
            bases.AddRange(type.GetInterfaces()
                .Where(contract => contract.IsVisible && !inherited.Contains(contract))
                .Select(TypeName)
                .Order(StringComparer.Ordinal));
        }

        if (bases.Count > 0)
            text.Append(" : ").AppendJoin(", ", bases);
        if (type.IsGenericTypeDefinition)
            text.Append(Constraints(type.GetGenericArguments()));
        return text.ToString();
    }

    // Public and protected members are what a plugin can use.
    private static bool IsPartOfTheApi(MemberInfo member) => member switch
    {
        // Operators are special names too, and a plugin calls them like any method.
        MethodInfo method => IsVisible(method) && method.Name != "<Clone>$" && !IsGeneratedRenderMethod(method)
            && (!method.IsSpecialName || method.Name.StartsWith("op_", StringComparison.Ordinal)),
        PropertyInfo property => property.GetAccessors(nonPublic: true).Any(IsVisible),
        FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
        ConstructorInfo constructor => IsVisible(constructor),
        EventInfo @event => @event.AddMethod is { } add && IsVisible(add),
        _ => false,
    };

    // The Razor compiler writes BuildRenderTree(RenderTreeBuilder) for every component; it is not something the author declared.
    private static bool IsGeneratedRenderMethod(MethodInfo method) =>
        string.Equals(method.Name, "BuildRenderTree", StringComparison.Ordinal)
        && method.GetParameters() is [{ ParameterType.FullName: "Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder" }];

    private static bool IsVisible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static string DescribeMember(MemberInfo member) => member switch
    {
        PropertyInfo property => DescribeProperty(property),
        FieldInfo field => DescribeField(field),
        MethodInfo method => $"{Visibility(method)}{Modifiers(method)}{TypeName(method.ReturnType)} {method.Name}"
            + (method.IsGenericMethodDefinition ? GenericParameters(method.GetGenericArguments()) : string.Empty)
            + $"({Parameters(method)})"
            + (method.IsGenericMethodDefinition ? Constraints(method.GetGenericArguments()) : string.Empty),
        ConstructorInfo constructor => $"{Visibility(constructor)}new({Parameters(constructor)})",
        EventInfo @event => $"{Visibility(@event.AddMethod!)}{Modifiers(@event.AddMethod!)}event {TypeName(@event.EventHandlerType!)} {@event.Name}",
        _ => member.Name,
    };

    private static MethodInfo? VisibleAccessor(MethodInfo? accessor) => accessor is not null && IsVisible(accessor) ? accessor : null;

    private static string DescribeProperty(PropertyInfo property)
    {
        var getter = VisibleAccessor(property.GetMethod);
        var setter = VisibleAccessor(property.SetMethod);
        var accessor = (getter ?? setter)!;
        var anyPublic = getter?.IsPublic == true || setter?.IsPublic == true;

        var text = new StringBuilder(PropertyMarkers(property));
        if (!anyPublic)
            text.Append("protected ");
        if (HasAttribute(property, "System.Runtime.CompilerServices.RequiredMemberAttribute"))
            text.Append("required ");
        text.Append(Modifiers(accessor)).Append(TypeName(property.PropertyType)).Append(' ').Append(property.Name);

        var index = property.GetIndexParameters();
        if (index.Length > 0)
            text.Append('[').AppendJoin(", ", index.Select(Parameter)).Append(']');

        text.Append(" {");
        if (getter is not null)
            text.Append(' ').Append(anyPublic && !getter.IsPublic ? "protected " : string.Empty).Append("get;");
        if (setter is not null)
        {
            var init = setter.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit));
            text.Append(' ').Append(anyPublic && !setter.IsPublic ? "protected " : string.Empty).Append(init ? "init;" : "set;");
        }

        return text.Append(" }").ToString();
    }

    private static string DescribeField(FieldInfo field)
    {
        var text = new StringBuilder(field.IsPublic ? string.Empty : "protected ");
        if (field.IsLiteral)
        {
            // A constant's value is compiled into the plugin, so a new value is a change a plugin only sees on rebuild.
            return text.Append("const ").Append(TypeName(field.FieldType)).Append(' ').Append(field.Name)
                .Append(" = ").Append(Literal(field.GetRawConstantValue())).ToString();
        }

        if (field.IsStatic)
            text.Append("static ");
        if (field.IsInitOnly)
            text.Append("readonly ");
        return text.Append("field ").Append(TypeName(field.FieldType)).Append(' ').Append(field.Name).ToString();
    }

    private static string Visibility(MethodBase method) => method.IsPublic ? string.Empty : "protected ";

    private static string Modifiers(MethodInfo method)
    {
        var text = method.IsStatic ? "static " : string.Empty;
        var overrides = method.GetBaseDefinition().DeclaringType != method.DeclaringType;
        if (method.IsAbstract)
            return text + "abstract ";
        if (method.IsVirtual && !method.IsFinal)
            return text + (overrides ? "override " : "virtual ");
        if (method.IsVirtual && method.IsFinal && overrides)
            return text + "sealed override ";
        return text;
    }

    private static string Parameters(MethodBase method)
    {
        var extension = method.IsDefined(typeof(ExtensionAttribute), inherit: false);
        return string.Join(", ", method.GetParameters().Select((parameter, position) =>
            (extension && position == 0 ? "this " : string.Empty) + Parameter(parameter)));
    }

    private static string PassingKeyword(ParameterInfo parameter)
    {
        if (parameter.IsOut)
            return "out ";
        if (HasAttribute(parameter, "System.Runtime.CompilerServices.RequiresLocationAttribute"))
            return "ref readonly ";
        return parameter.IsIn ? "in " : "ref ";
    }

    private static string Parameter(ParameterInfo parameter)
    {
        var text = new StringBuilder();
        if (parameter.IsDefined(typeof(ParamArrayAttribute), inherit: false)
            || HasAttribute(parameter, "System.Runtime.CompilerServices.ParamCollectionAttribute"))
            text.Append("params ");

        var type = parameter.ParameterType;
        if (type.IsByRef)
        {
            text.Append(PassingKeyword(parameter));
            type = type.GetElementType()!;
        }

        text.Append(TypeName(type)).Append(' ').Append(parameter.Name);
        if (parameter.IsOptional)
            text.Append(" = ").Append(parameter.HasDefaultValue ? DefaultValue(type, parameter.RawDefaultValue) : "default");
        return text.ToString();
    }

    // The metadata keeps no value for a struct's default (a CancellationToken = default, for example), so it reads as null;
    // a struct cannot be null, and the line says what the plugin's compiler fills in.
    private static string DefaultValue(Type type, object? value) =>
        value is null && type.IsValueType && Nullable.GetUnderlyingType(type) is null ? "default" : Literal(value);

    private static string Literal(object? value) => value switch
    {
        null => "null",
        string text => "\"" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal) + "\"",
        bool flag => flag ? "true" : "false",
        char character => "'" + character + "'",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? "null",
    };

    private static string GenericParameters(Type[] parameters) => "<" + string.Join(", ", parameters.Select(parameter =>
    {
        var variance = parameter.GenericParameterAttributes & GenericParameterAttributes.VarianceMask;
        return variance switch
        {
            GenericParameterAttributes.Covariant => "out ",
            GenericParameterAttributes.Contravariant => "in ",
            _ => string.Empty,
        } + parameter.Name;
    })) + ">";

    private static string Constraints(Type[] parameters)
    {
        var text = new StringBuilder();
        foreach (var parameter in parameters)
        {
            var attributes = parameter.GenericParameterAttributes;
            var parts = new List<string>();
            if (attributes.HasFlag(GenericParameterAttributes.ReferenceTypeConstraint))
                parts.Add("class");

            var isStruct = attributes.HasFlag(GenericParameterAttributes.NotNullableValueTypeConstraint);
            if (isStruct)
                parts.Add(HasAttribute(parameter, "System.Runtime.CompilerServices.IsUnmanagedAttribute") ? "unmanaged" : "struct");

            parts.AddRange(parameter.GetGenericParameterConstraints()
                .Where(constraint => !(isStruct && constraint == typeof(ValueType)))
                .Select(TypeName)
                .Order(StringComparer.Ordinal));
            if (attributes.HasFlag(GenericParameterAttributes.DefaultConstructorConstraint) && !isStruct)
                parts.Add("new()");
            if (attributes.HasFlag(GenericParameterAttributes.AllowByRefLike))
                parts.Add("allows ref struct");

            if (parts.Count > 0)
                text.Append(" where ").Append(parameter.Name).Append(" : ").AppendJoin(", ", parts);
        }

        return text.ToString();
    }

    private static bool HasAttribute(MemberInfo member, string fullName) =>
        member.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == fullName);

    private static bool HasAttribute(ParameterInfo parameter, string fullName) =>
        parameter.CustomAttributes.Any(attribute => attribute.AttributeType.FullName == fullName);

    private static string PropertyMarkers(PropertyInfo property)
    {
        var markers = new StringBuilder();

        // A parameter that takes the attributes nothing else matches is what lets a plugin pass class, data-* or aria-*
        // to the component; without it the same markup throws when it renders, so the flag is part of the line.
        if (property.GetCustomAttribute<ParameterAttribute>() is { } parameter)
            markers.Append(parameter.CaptureUnmatchedValues ? "[Parameter CaptureUnmatchedValues] " : "[Parameter] ");
        if (property.GetCustomAttribute<CascadingParameterAttribute>() is { } cascading)
            markers.Append(cascading.Name is null ? "[CascadingParameter] " : $"[CascadingParameter {cascading.Name}] ");
        if (Attribute.IsDefined(property, typeof(EditorRequiredAttribute)))
            markers.Append("[EditorRequired] ");
        return markers.ToString();
    }

    private static string KindOf(Type type)
    {
        if (type.IsEnum)
            return "enum";
        if (type.IsInterface)
            return "interface";
        return type.IsValueType ? "struct" : "class";
    }

    private static string TypeName(Type type)
    {
        if (type.IsByRef)
            return "ref " + TypeName(type.GetElementType()!);
        if (type.IsArray)
            return TypeName(type.GetElementType()!) + "[" + new string(',', type.GetArrayRank() - 1) + "]";
        if (type.IsGenericParameter)
            return type.Name;

        // The namespace (or the type that holds a nested type) is part of the name, so two types of the same name in different
        // namespaces are told apart.
        var simple = type.IsGenericType ? type.Name[..type.Name.IndexOf('`', StringComparison.Ordinal)] : type.Name;
        var container = type.DeclaringType is { } holder ? TypeName(holder) : type.Namespace;
        var qualified = string.IsNullOrEmpty(container) ? simple : container + "." + simple;
        if (!type.IsGenericType)
            return qualified;

        // A nested type of a generic holder repeats the holder's arguments; only its own are listed.
        var own = type.GetGenericArguments().Skip(type.DeclaringType?.GetGenericArguments().Length ?? 0);
        return $"{qualified}<{string.Join(", ", own.Select(TypeName))}>";
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Quasar.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
