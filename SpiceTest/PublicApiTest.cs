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
using Apache.Arrow.Ipc;
using Spice;
using Spice.Query;

namespace SpiceTest;

/// <summary>
/// Pins the parts of the public API that 1.0 decided on purpose. Package validation
/// (<c>dotnet pack</c>) catches a member that is removed or changed; these catch one that is
/// added back.
/// </summary>
public class PublicApiTest
{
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
    /// The methods that stream a result return the same reader, and what
    /// <see cref="AsyncQuery.GetResultsAsync"/> returns can be read the same way.
    /// </summary>
    [Test]
    public void EveryQueryMethod_ReturnsAnArrowArrayStream()
    {
        var streaming = typeof(SpiceClient).GetMethods()
            .Where(method => method.Name is nameof(SpiceClient.SqlAsync) or nameof(SpiceClient.SqlWithParamsAsync))
            .Select(method => method.ReturnType)
            .ToArray();
        var asyncResults = typeof(AsyncQuery).GetMethod(nameof(AsyncQuery.GetResultsAsync))!.ReturnType;

        Assert.Multiple(() =>
        {
            Assert.That(streaming, Has.Length.EqualTo(3));
            Assert.That(streaming, Is.All.EqualTo(typeof(Task<QueryResultReader>)));
            Assert.That(asyncResults, Is.EqualTo(typeof(Task<IArrowArrayStream>)));
        });
    }

    /// <summary>
    /// A public method named <c>...Async</c> without a token cannot be cancelled by its caller.
    /// The <c>params</c> overloads are the exception: a token cannot follow a <c>params</c>
    /// array, so each has a sibling that takes the parameters as a collection and a token.
    /// </summary>
    [Test]
    public void EveryAsyncMethod_TakesACancellationToken()
    {
        var withoutToken = new[] { typeof(SpiceClient), typeof(AsyncQuery) }
            .SelectMany(type => type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .Where(method => method.Name.EndsWith("Async", StringComparison.Ordinal))
            .Where(method => method.GetParameters().LastOrDefault()?.ParameterType != typeof(CancellationToken))
            .Select(method => $"{method.DeclaringType!.Name}.{method.Name}({string.Join(", ", method.GetParameters().Select(p => p.ParameterType.Name))})")
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.That(withoutToken, Is.EqualTo(ParamsOverloads));
    }
}
