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

using Grpc.Core;
using Spice.Errors;
using Spice.Flight;
using static SpiceTest.FlightSqlTestServer;

namespace SpiceTest;

/// <summary>
/// What a failed sign-in reports. A Spice Cloud key is exchanged for a session token when the
/// client is built. <see cref="SpiceStatus.FailedToAuthenticate"/> means the runtime refused
/// the key (gRPC <c>UNAUTHENTICATED</c>); a sign-in that fails for another reason, such as a
/// runtime that cannot be reached, reports the status of that reason, like every other call.
/// </summary>
[TestFixture]
public class SignInStatusTest
{
    // The handshake is used for a Spice Cloud key at a Spice Cloud address. The internal
    // constructor asks for it directly, so the tests can aim it at a local server.
    private static SpiceFlightClient SignIn(string address) => new SpiceFlightClient(
        address, maxRetries: 0, appId: "app", apiKey: "secret", userAgent: null, useTls: false, bearerAuth: false);

    [Test]
    public async Task ASignInTheRuntimeRefuses_IsFailedToAuthenticate()
    {
        var state = new ServerState();
        state.Failures[HandshakeRpc] = new Status(StatusCode.Unauthenticated, "invalid API key");
        await using var app = await StartServerAsync(state);

        var thrown = Assert.Throws<SpiceException>(() => SignIn(app.Urls.First()).Dispose());

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.FailedToAuthenticate));
            Assert.That(thrown.Message, Does.Contain("invalid API key"));
            Assert.That(thrown.InnerException, Is.InstanceOf<RpcException>());
        });
    }

    [TestCase(StatusCode.Unavailable, SpiceStatus.Unavailable)]
    [TestCase(StatusCode.DeadlineExceeded, SpiceStatus.DeadlineExceeded)]
    [TestCase(StatusCode.PermissionDenied, SpiceStatus.PermissionDenied)]
    [TestCase(StatusCode.ResourceExhausted, SpiceStatus.ResourceExhausted)]
    [TestCase(StatusCode.Internal, SpiceStatus.Internal)]
    public async Task ASignInThatFailsForAnotherReason_ReportsThatReason(StatusCode transportStatus, SpiceStatus expected)
    {
        var state = new ServerState();
        state.Failures[HandshakeRpc] = new Status(transportStatus, "the runtime's own words");
        await using var app = await StartServerAsync(state);

        var thrown = Assert.Throws<SpiceException>(() => SignIn(app.Urls.First()).Dispose());

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(expected));
            Assert.That(thrown.Message, Does.Contain("the runtime's own words"));
            Assert.That(thrown.InnerException, Is.InstanceOf<RpcException>());
        });
    }

    [Test]
    public void ASignInToARuntimeThatCannotBeReached_IsUnavailable()
    {
        var thrown = Assert.Throws<SpiceException>(() => SignIn("http://127.0.0.1:1").Dispose());

        Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.Unavailable));
    }

    [Test]
    public async Task ASignInTheRuntimeNeverEnds_IsBounded()
    {
        var state = new ServerState { Handshake = HandshakeKind.NoTokenAndNeverEnds };
        await using var app = await StartServerAsync(state);
        var before = SpiceFlightClient.SignInCompletionTimeout;
        SpiceFlightClient.SignInCompletionTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var thrown = Assert.Throws<SpiceException>(() => SignIn(app.Urls.First()).Dispose());

            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.DeadlineExceeded));
        }
        finally
        {
            SpiceFlightClient.SignInCompletionTimeout = before;
        }
    }

    [Test]
    public void ASignInTheRuntimeNeverAnswers_IsBounded()
    {
        using var silent = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        silent.Start();
        var port = ((System.Net.IPEndPoint)silent.LocalEndpoint).Port;
        var before = SpiceFlightClient.SignInTimeout;
        SpiceFlightClient.SignInTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            var thrown = Assert.Throws<SpiceException>(() => SignIn($"http://127.0.0.1:{port}").Dispose());

            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.DeadlineExceeded));
        }
        finally
        {
            SpiceFlightClient.SignInTimeout = before;
        }
    }

    [Test]
    public async Task ATokenInTheTrailers_IsAccepted()
    {
        var state = new ServerState { Result = ResultKind.Fixed, Handshake = HandshakeKind.TokenInTrailers };
        await using var app = await StartServerAsync(state);

        using var client = SignIn(app.Urls.First());
        using (await client.SqlAsync("SELECT 1"))
        {
        }

        Assert.That(state.Calls.Last().Authorization, Is.EqualTo(SessionToken));
    }

    [Test]
    public async Task ASignInThatEndsWithoutAToken_IsFailedToAuthenticate()
    {
        var state = new ServerState { Handshake = HandshakeKind.NoToken };
        await using var app = await StartServerAsync(state);

        var thrown = Assert.Throws<SpiceException>(() => SignIn(app.Urls.First()).Dispose());

        Assert.Multiple(() =>
        {
            Assert.That(thrown!.Status, Is.EqualTo(SpiceStatus.FailedToAuthenticate));
            Assert.That(thrown.Message, Does.Contain("no authorization token"));
        });
    }

    [Test]
    public async Task ASignInThatSucceeds_SendsTheSessionTokenOnTheNextCall()
    {
        var state = new ServerState { Result = ResultKind.Fixed };
        await using var app = await StartServerAsync(state);

        using var client = SignIn(app.Urls.First());
        using (await client.SqlAsync("SELECT 1"))
        {
        }

        var calls = state.Calls.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(calls[0].Rpc, Is.EqualTo(HandshakeRpc));
            Assert.That(calls[0].Authorization, Does.StartWith("Basic "));
            Assert.That(calls.Skip(1).Select(call => call.Authorization), Has.All.EqualTo(SessionToken));
        });
    }
}
