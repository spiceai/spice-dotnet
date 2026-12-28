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

using System.Net;
using System.Net.Sockets;
using System.Text;
using Spice;

namespace SpiceTest;

/// <summary>
/// An HTTP address with white space around it, such as one read from a file or an environment
/// variable that ends in a line break, names the same runtime as the address without it:
/// <c>Build()</c> reads its scheme from the trimmed address, and the Flight address is trimmed
/// before it is used. Uses a loopback <see cref="HttpListener"/>; no Spice runtime is required.
/// </summary>
public class HttpAddressWhitespaceTest
{
    private static readonly Dictionary<string, (HttpStatusCode Status, string Body)> Routes = new()
    {
        ["/health"] = (HttpStatusCode.OK, "ok"),
        ["/v1/ready"] = (HttpStatusCode.OK, "ready"),
        ["/v1/status"] = (HttpStatusCode.OK, """[{"name":"http","endpoint":"127.0.0.1:8090","status":"Ready"}]"""),
        ["/v1/datasets/taxi_trips/acceleration/refresh"] = (HttpStatusCode.Created, ""),
    };

    private static async Task<(T Result, string Path)> CallAsync<T>(string addressFormat, Func<SpiceClient, Task<T>> action)
    {
        var port = GetFreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var serverTask = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync().ConfigureAwait(false);
            var path = context.Request.Url!.AbsolutePath;
            var (status, body) = Routes.TryGetValue(path, out var route)
                ? route
                : (HttpStatusCode.NotFound, "");
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Response.StatusCode = (int)status;
            context.Response.ContentLength64 = bytes.Length;
            await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
            context.Response.Close();
            return path;
        });

        using var client = new SpiceClientBuilder()
            .WithHttpAddress(string.Format(System.Globalization.CultureInfo.InvariantCulture, addressFormat, $"http://127.0.0.1:{port}"))
            .Build();

        // A call that fails before it sends a request leaves the listener waiting: it is stopped
        // when this method returns, so the server task is awaited only after a call that succeeded.
        var result = await action(client).ConfigureAwait(false);
        return (result, await serverTask.ConfigureAwait(false));
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [TestCase(" {0} ")]
    [TestCase("{0}\n")]
    [TestCase("{0}\r\n")]
    [TestCase("\t{0}/ ")]
    public async Task IsSpiceReady_ReachesTheRuntime(string addressFormat)
    {
        var (ready, path) = await CallAsync(addressFormat, client => client.IsSpiceReadyAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/v1/ready"));
            Assert.That(ready, Is.True);
        });
    }

    [TestCase(" {0} ")]
    [TestCase("{0}\n")]
    public async Task IsSpiceHealthy_ReachesTheRuntime(string addressFormat)
    {
        var (healthy, path) = await CallAsync(addressFormat, client => client.IsSpiceHealthyAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/health"));
            Assert.That(healthy, Is.True);
        });
    }

    [TestCase(" {0} ")]
    [TestCase("{0}\n")]
    public async Task GetRuntimeStatus_ReachesTheRuntime(string addressFormat)
    {
        var (components, path) = await CallAsync(addressFormat, client => client.GetRuntimeStatusAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/v1/status"));
            Assert.That(components, Has.Count.EqualTo(1));
        });
    }

    [TestCase(" {0} ")]
    [TestCase("{0}\n")]
    public async Task RefreshDataset_ReachesTheRuntime(string addressFormat)
    {
        var (_, path) = await CallAsync(addressFormat, async client =>
        {
            await client.RefreshDatasetAsync("taxi_trips").ConfigureAwait(false);
            return true;
        });

        Assert.That(path, Is.EqualTo("/v1/datasets/taxi_trips/acceleration/refresh"));
    }
}
