/*
Copyright 2026 The Spice.ai OSS Authors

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

using Spice;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// A builder can build more than one client. Each <c>Build()</c> returns a client of its own,
/// made from the settings the builder has at that moment: what the builder is given later, and
/// what happens to another client it built, does not reach a client that already exists.
/// </summary>
[TestFixture]
public class BuilderIndependenceTest
{
    private static readonly string[] BearerKeyA = { "Bearer key-a" };
    private static readonly string[] BearerKeyB = { "Bearer key-b" };
    private static readonly string[] KeyAThenKeyB = { "key-a", "key-b" };

    private static async Task<string[]> AuthorizationsOfAQueryAsync(SpiceClient client, ServerState state)
    {
        var before = state.Calls.Count;
        (await client.SqlAsync("SELECT 1")).Dispose();
        return state.Calls.Skip(before).Select(call => call.Authorization ?? string.Empty).Distinct().ToArray();
    }

    [Test]
    public void EachBuild_ReturnsAClientOfItsOwn()
    {
        var builder = new SpiceClientBuilder();

        using var first = builder.Build();
        using var second = builder.Build();

        Assert.That(second, Is.Not.SameAs(first));
    }

    // The key is the setting that matters most here: a client that was built to act for one
    // tenant must not start sending another tenant's key.
    [Test]
    public async Task AClientBuiltEarlier_KeepsTheApiKeyItWasBuiltWith()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var flight = await StartServerAsync(state);
        await using var http = await HealthEndpointServer.StartAsync();
        var builder = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(flight))
            .WithHttpAddress(http.Address)
            .WithMaxRetries(0)
            .WithApiKey("key-a");

        using var first = builder.Build();
        using var second = builder.WithApiKey("key-b").Build();

        var flightKeyOfFirst = await AuthorizationsOfAQueryAsync(first, state);
        var flightKeyOfSecond = await AuthorizationsOfAQueryAsync(second, state);
        await first.IsSpiceHealthyAsync();
        await second.IsSpiceHealthyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(flightKeyOfFirst, Is.EqualTo(BearerKeyA));
            Assert.That(flightKeyOfSecond, Is.EqualTo(BearerKeyB));
            Assert.That(http.ApiKeys, Is.EqualTo(KeyAThenKeyB));
        });
    }

    [Test]
    public async Task AClientBuiltEarlier_KeepsTheAddressesItWasBuiltWith()
    {
        var stateA = new ServerState { Result = ResultKind.Fixed };
        var stateB = new ServerState { Result = ResultKind.Fixed };
        await using var flightA = await StartServerAsync(stateA);
        await using var flightB = await StartServerAsync(stateB);
        await using var httpA = await HealthEndpointServer.StartAsync();
        await using var httpB = await HealthEndpointServer.StartAsync();
        var builder = new SpiceClientBuilder()
            .WithFlightAddress(FlightAddress(flightA))
            .WithHttpAddress(httpA.Address)
            .WithMaxRetries(0);

        using var first = builder.Build();
        using var second = builder.WithFlightAddress(FlightAddress(flightB)).WithHttpAddress(httpB.Address).Build();

        (await first.SqlAsync("SELECT 1")).Dispose();
        await first.IsSpiceHealthyAsync();

        Assert.Multiple(() =>
        {
            Assert.That(first.FlightAddress, Is.EqualTo(FlightAddress(flightA)));
            Assert.That(first.HttpAddress, Is.EqualTo(httpA.Address));
            Assert.That(second.FlightAddress, Is.EqualTo(FlightAddress(flightB)));
            Assert.That(second.HttpAddress, Is.EqualTo(httpB.Address));
            Assert.That(stateA.Calls.Count(call => call.Rpc == DoGetRpc), Is.EqualTo(1), "the first client's query");
            Assert.That(stateB.Calls, Is.Empty);
            Assert.That(httpA.ApiKeys, Has.Count.EqualTo(1), "the first client's HTTP call");
            Assert.That(httpB.ApiKeys, Is.Empty);
        });
    }

    [Test]
    public async Task DisposingOneClient_LeavesTheOthersUsable()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var flight = await StartServerAsync(state);
        var builder = new SpiceClientBuilder().WithFlightAddress(FlightAddress(flight)).WithMaxRetries(0);

        var first = builder.Build();
        using var second = builder.Build();
        first.Dispose();
        using var third = builder.Build();

        Assert.Multiple(() =>
        {
            Assert.That(async () => (await second.SqlAsync("SELECT 1")).Dispose(), Throws.Nothing);
            Assert.That(async () => (await third.SqlAsync("SELECT 1")).Dispose(), Throws.Nothing);
            Assert.That(async () => await first.SqlAsync("SELECT 1"), Throws.InstanceOf<ObjectDisposedException>());
        });
    }

    // Build() checks the settings it is given. When it refuses them, the clients built before
    // are not touched.
    [Test]
    public async Task ABuildThatIsRefused_LeavesEarlierClientsAsTheyWere()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var flight = await StartServerAsync(state);
        var builder = new SpiceClientBuilder().WithFlightAddress(FlightAddress(flight)).WithMaxRetries(0);
        using var first = builder.Build();

        Assert.Throws<InvalidOperationException>(() => builder.WithTls().Build());

        using var reader = await first.SqlAsync("SELECT 1");
        Assert.That(state.Calls.Count(call => call.Rpc == DoGetRpc), Is.EqualTo(1));
    }
}
