/*
Copyright 2024 The Spice.ai OSS Authors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/


using System.Reflection;
using Spice;
using Spice.Query;

namespace SpiceTest;

/// <summary>
/// Pins the public API. Package validation (<c>dotnet pack</c>) catches a member that is
/// removed or changed since the last release; these catch one that is added, and they state the
/// rules the API follows. <c>PublicApi.txt</c> lists every public type and member.
/// </summary>
public class PublicApiTest
{
    private const BindingFlags Declared =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    private static readonly string[] PublicTypes =
    {
        "Spice.Datasets.RefreshMode",
        "Spice.Datasets.RefreshOptions",
        "Spice.Errors.SpiceException",
        "Spice.Errors.SpiceStatus",
        "Spice.Nsql.NsqlField",
        "Spice.Nsql.NsqlRequest",
        "Spice.Nsql.NsqlResponse",
        "Spice.Nsql.NsqlSchema",
        "Spice.Params.Param",
        "Spice.Query.ActiveQuery",
        "Spice.Query.AsyncQuery",
        "Spice.Query.QueryResultReader",
        "Spice.Query.QueryStatus",
        "Spice.Query.QueryStatusExtensions",
        "Spice.Search.SearchMatch",
        "Spice.Search.SearchRequest",
        "Spice.Search.SearchResponse",
        "Spice.SpiceClient",
        "Spice.SpiceClientBuilder",
        "Spice.Status.ComponentStatus",
        "Spice.Status.ConnectionDetails",
    };

    private static readonly string[] ClientProperties = { "FlightAddress", "HttpAddress" };

    private static readonly string[] ParamsOverloads =
    {
        "SpiceClient.QueryWithParamsAsync(String, Object[])",
        "SpiceClient.SqlWithParamsAsync(String, Object[])",
    };

    [Test]
    public void PublicTypes_AreTheOnesTheSdkDocuments()
    {
        var exported = typeof(SpiceClient).Assembly.GetExportedTypes()
            .Select(type => type.FullName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.That(exported, Is.EqualTo(PublicTypes));
    }

    /// <summary>
    /// Anything added to the public API, or changed in it, shows up here as a difference from
    /// <c>PublicApi.txt</c>. A change that is meant is made in that file too, and in the release
    /// notes.
    /// </summary>
    [Test]
    public void ThePublicApi_IsTheOneRecorded()
    {
        var recorded = File.ReadAllLines(Path.Combine(TestContext.CurrentContext.TestDirectory, "PublicApi.txt"))
            .Where(line => !IsNetStandardBuild || !OnlyInTheNetBuilds.Contains(line.Trim()))
            .ToArray();
        var actual = typeof(SpiceClient).Assembly.GetExportedTypes()
            .OrderBy(type => type.FullName, StringComparer.Ordinal)
            .SelectMany(Describe)
            .ToArray();

        var actualFile = Path.Combine(TestContext.CurrentContext.WorkDirectory, "PublicApi.actual.txt");
        File.WriteAllLines(actualFile, actual);

        Assert.That(actual, Is.EqualTo(recorded), $"The public API is not the one in PublicApi.txt. What it is now was written to {actualFile}.");
    }

    // .NET Standard 2.0 has no DateOnly, TimeOnly or Half, so its build has no factory for them.
    private static readonly string[] OnlyInTheNetBuilds =
    {
        "static Spice.Params.Param Date32(System.DateOnly date)",
        "static Spice.Params.Param HalfFloat(System.Half value)",
        "static Spice.Params.Param Time64(System.TimeOnly time, Apache.Arrow.Types.TimeUnit unit = 2)",
    };

    private static bool IsNetStandardBuild =>
        typeof(SpiceClient).Assembly.GetCustomAttribute<System.Runtime.Versioning.TargetFrameworkAttribute>()!
            .FrameworkName.StartsWith(".NETStandard", StringComparison.Ordinal);

    private static IEnumerable<string> Describe(Type type)
    {
        var kind = type.IsEnum ? "enum"
            : type.IsInterface ? "interface"
            : type.IsValueType ? "struct"
            : type.IsAbstract && type.IsSealed ? "static class"
            : type.IsSealed ? "sealed class"
            : type.IsAbstract ? "abstract class"
            : "class";
        var inherited = type.BaseType?.GetInterfaces() ?? Type.EmptyTypes;
        var bases = new[] { type.BaseType }
            .Where(parent => parent != null && parent != typeof(object) && parent != typeof(ValueType) && parent != typeof(Enum))
            .Select(parent => Name(parent!))
            .Concat(type.GetInterfaces().Except(inherited).Select(Name).OrderBy(name => name, StringComparer.Ordinal))
            .ToArray();

        yield return $"{kind} {type.FullName}{(bases.Length > 0 ? " : " + string.Join(", ", bases) : string.Empty)}";

        var members = type.GetMembers(Declared)
            .Select(Describe)
            .Where(member => member != null)
            .OrderBy(member => member, StringComparer.Ordinal);
        foreach (var member in members)
        {
            yield return "    " + member;
        }
    }

    private static string? Describe(MemberInfo member) => member switch
    {
        ConstructorInfo constructor when IsVisible(constructor) =>
            $"{Access(constructor)}.ctor({Parameters(constructor)})",
        MethodInfo { IsSpecialName: false } method when IsVisible(method) =>
            $"{Access(method)}{Name(method.ReturnType)} {method.Name}{TypeParameters(method)}({Parameters(method)})",
        PropertyInfo property when Accessors(property).Length > 0 =>
            $"{Access(property.GetAccessors(true)[0])}{Name(property.PropertyType)} {property.Name} {{ {string.Join(" ", Accessors(property))} }}",
        FieldInfo { IsSpecialName: false } field when field.DeclaringType!.IsEnum =>
            $"{field.Name} = {Convert.ToInt64(field.GetRawConstantValue(), System.Globalization.CultureInfo.InvariantCulture)}",
        FieldInfo { IsSpecialName: false } field when field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly =>
            $"{(field.IsLiteral ? "const " : field.IsStatic ? "static " : string.Empty)}{Name(field.FieldType)} {field.Name}",
        EventInfo @event when IsVisible(@event.AddMethod!) => $"event {Name(@event.EventHandlerType!)} {@event.Name}",
        _ => null,
    };

    private static bool IsVisible(MethodBase method) => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly;

    private static string Access(MethodBase method) =>
        (method.IsPublic ? string.Empty : "protected ") + (method.IsStatic ? "static " : string.Empty);

    private static string[] Accessors(PropertyInfo property) => new[] { (property.GetMethod, "get;"), (property.SetMethod, "set;") }
        .Where(accessor => accessor.Item1 != null && IsVisible(accessor.Item1))
        .Select(accessor => accessor.Item2)
        .ToArray();

    private static string TypeParameters(MethodInfo method) =>
        method.IsGenericMethodDefinition ? $"<{string.Join(", ", method.GetGenericArguments().Select(Name))}>" : string.Empty;

    private static string Parameters(MethodBase method) => string.Join(", ", method.GetParameters().Select(parameter =>
        (parameter.IsDefined(typeof(ParamArrayAttribute)) ? "params " : string.Empty)
        + $"{Name(parameter.ParameterType)} {parameter.Name}"
        + (parameter.HasDefaultValue ? $" = {parameter.RawDefaultValue ?? "default"}" : string.Empty)));

    private static string Name(Type type)
    {
        if (type.IsArray)
        {
            return Name(type.GetElementType()!) + "[]";
        }

        if (Nullable.GetUnderlyingType(type) is { } underlying)
        {
            return Name(underlying) + "?";
        }

        if (type.IsGenericParameter)
        {
            return type.Name;
        }

        var name = type.Namespace == null ? type.Name : $"{type.Namespace}.{type.Name}";
        if (!type.IsGenericType)
        {
            return name;
        }

        return $"{name.Substring(0, name.IndexOf('`'))}<{string.Join(", ", type.GetGenericArguments().Select(Name))}>";
    }

    /// <summary>
    /// A client lives as long as the application. Its API key must not be readable from it,
    /// where a logger or serializer that walks public properties would pick it up.
    /// </summary>
    [Test]
    public void SpiceClient_ExposesOnlyItsAddresses()
    {
        var properties = typeof(SpiceClient)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static)
            .Select(property => property.Name)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.That(properties, Is.EqualTo(ClientProperties));
    }

    [Test]
    public void SpiceClient_IsCreatedOnlyByTheBuilder()
    {
        Assert.Multiple(() =>
        {
            Assert.That(typeof(SpiceClient).GetConstructors(BindingFlags.Public | BindingFlags.Instance), Is.Empty);
            Assert.That(typeof(SpiceClient).IsSealed, Is.True);
        });
    }

    /// <summary>
    /// Every method that returns the result of a query returns the same reader, so code that
    /// reads results does not depend on which method produced them.
    /// </summary>
    [Test]
    public void EveryQueryMethod_ReturnsTheSameReader()
    {
        var returnTypes = typeof(SpiceClient).GetMethods()
            .Where(method => method.Name is nameof(SpiceClient.SqlAsync) or nameof(SpiceClient.SqlWithParamsAsync))
            .Select(method => method.ReturnType)
            .Append(typeof(AsyncQuery).GetMethod(nameof(AsyncQuery.GetResultsAsync))!.ReturnType)
            .ToArray();

        Assert.That(returnTypes, Has.Length.EqualTo(4));
        Assert.That(returnTypes, Is.All.EqualTo(typeof(Task<QueryResultReader>)));
    }

    /// <summary>
    /// A public method that returns a task without taking a token cannot be cancelled by its
    /// caller. The <c>params</c> overloads are the exception: a token cannot follow a
    /// <c>params</c> array, so each has a sibling that takes the parameters as a collection and
    /// a token.
    /// </summary>
    [Test]
    public void EveryAsyncMethod_TakesACancellationToken()
    {
        var withoutToken = typeof(SpiceClient).Assembly.GetExportedTypes()
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(method => method.Name.EndsWith("Async", StringComparison.Ordinal) || IsAwaitable(method.ReturnType))
            .Where(method => method.GetParameters().LastOrDefault()?.ParameterType != typeof(CancellationToken))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.That(withoutToken, Is.EqualTo(ParamsOverloads));
    }

    private static bool IsAwaitable(Type type) =>
        typeof(Task).IsAssignableFrom(type)
        || type == typeof(ValueTask)
        || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>));

    /// <summary>
    /// A class of the SDK is not a base class: none has a member meant to be overridden. The
    /// exception type is the one left open, as exception types are.
    /// </summary>
    [Test]
    public void EveryClass_IsSealed_ExceptTheException()
    {
        var open = typeof(SpiceClient).Assembly.GetExportedTypes()
            .Where(type => type.IsClass && !type.IsSealed)
            .Select(type => type.FullName)
            .ToArray();

        Assert.That(open, Is.EqualTo(OpenClasses));
    }

    private static readonly string[] OpenClasses = { "Spice.Errors.SpiceException" };
}
