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
/// Verifies the paths the client requests when the HTTP address ends in a slash, using a
/// loopback <see cref="HttpListener"/> that, like the runtime, answers 404 for any other path.
/// No Spice runtime or network access is required.
/// </summary>
public class HttpAddressTrailingSlashTest
{
    private static readonly Dictionary<string, (HttpStatusCode Status, string Body)> Routes = new()
    {
        ["/health"] = (HttpStatusCode.OK, "ok"),
        ["/v1/ready"] = (HttpStatusCode.OK, "ready"),
        ["/v1/status"] = (HttpStatusCode.OK, """[{"name":"http","endpoint":"127.0.0.1:8090","status":"Ready"}]"""),
        ["/v1/datasets/taxi_trips/acceleration/refresh"] = (HttpStatusCode.Created, ""),
    };

    private static async Task<(T Result, string Path)> CallAsync<T>(string addressSuffix, Func<SpiceClient, Task<T>> action)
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
            .WithHttpAddress($"http://127.0.0.1:{port}{addressSuffix}")
            .Build();
        T result;
        try
        {
            result = await action(client).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            var requested = await serverTask.ConfigureAwait(false);
            throw new AssertionException($"The call failed after requesting '{requested}': {e.Message}", e);
        }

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

    [TestCase("")]
    [TestCase("/")]
    [TestCase("//")]
    public async Task Test_IsSpiceReady_RequestsReadyPath(string addressSuffix)
    {
        var (ready, path) = await CallAsync(addressSuffix, client => client.IsSpiceReadyAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/v1/ready"));
            Assert.That(ready, Is.True);
        });
    }

    [TestCase("")]
    [TestCase("/")]
    public async Task Test_IsSpiceHealthy_RequestsHealthPath(string addressSuffix)
    {
        var (healthy, path) = await CallAsync(addressSuffix, client => client.IsSpiceHealthyAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/health"));
            Assert.That(healthy, Is.True);
        });
    }

    [TestCase("")]
    [TestCase("/")]
    public async Task Test_GetRuntimeStatus_RequestsStatusPath(string addressSuffix)
    {
        var (components, path) = await CallAsync(addressSuffix, client => client.GetRuntimeStatusAsync());

        Assert.Multiple(() =>
        {
            Assert.That(path, Is.EqualTo("/v1/status"));
            Assert.That(components, Has.Count.EqualTo(1));
        });
    }

    [TestCase("")]
    [TestCase("/")]
    public async Task Test_RefreshDataset_RequestsRefreshPath(string addressSuffix)
    {
        var (_, path) = await CallAsync(addressSuffix, async client =>
        {
            await client.RefreshDatasetAsync("taxi_trips").ConfigureAwait(false);
            return true;
        });

        Assert.That(path, Is.EqualTo("/v1/datasets/taxi_trips/acceleration/refresh"));
    }
}
