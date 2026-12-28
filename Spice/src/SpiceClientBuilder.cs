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

using Spice.Auth;
using Spice.Common;
using Spice.Config;

namespace Spice;

/// <summary>
/// Configures and creates <see cref="SpiceClient"/> instances.
/// </summary>
/// <remarks>
/// A builder can be used more than once. Each <see cref="Build"/> returns a new client made from
/// the settings the builder has at that moment. Changing the builder afterwards, building again,
/// or disposing another client does not affect a client that was already built.
/// </remarks>
public sealed class SpiceClientBuilder
{
    // Holds the settings. It is never initialized and never handed out: Build() copies it.
    private readonly SpiceClient _spiceClient = new();

    /// <summary>
    /// Sets the client's flight address.
    /// </summary>
    /// <param name="flightAddress">Flight address the client will query</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <remarks>
    /// Accepts <c>grpc://</c>, <c>grpc+tcp://</c>, <c>grpc+tls://</c>, <c>http://</c>, and <c>https://</c>
    /// addresses. <c>grpc+tls://</c> and <c>https://</c> connect over TLS. An address without a
    /// scheme connects over TLS when TLS is asked for. An address with a scheme that has no TLS
    /// contradicts a TLS setting: <see cref="Build"/> refuses that pair.
    /// </remarks>
    /// <exception cref="System.ArgumentException">Thrown when flightAddress is null or whitespace, or uses an unsupported scheme.</exception>
    public SpiceClientBuilder WithFlightAddress(string flightAddress)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(flightAddress);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(flightAddress, nameof(flightAddress));
#endif
        // Validate the scheme up front so a bad address fails here rather than in Build().
        FlightAddress.Normalize(flightAddress, _spiceClient.UseTls, out _);
        _spiceClient.FlightAddress = flightAddress;
        _spiceClient.FlightAddressSetByCaller = true;
        return this;
    }

    /// <summary>
    /// Sets the client's HTTP address.
    /// </summary>
    /// <param name="httpAddress">HTTP address for runtime operations</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <remarks>
    /// An <c>https://</c> address connects over TLS. Any other address contradicts a TLS
    /// setting: <see cref="Build"/> refuses that pair.
    /// </remarks>
    /// <exception cref="System.ArgumentException">Thrown when httpAddress is null or whitespace.</exception>
    public SpiceClientBuilder WithHttpAddress(string httpAddress)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(httpAddress);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(httpAddress, nameof(httpAddress));
#endif
        _spiceClient.HttpAddress = httpAddress;
        _spiceClient.HttpAddressSetByCaller = true;
        return this;
    }

    /// <summary>
    /// Sets the client's API key.
    /// </summary>
    /// <remarks>
    /// Accepts a plain key, as configured on a Spice OSS runtime secured with an API key, or a
    /// Spice Cloud key in the form <c>appId|key</c>. HTTP calls always send the full key as
    /// <c>X-API-Key</c>. On Flight calls, a plain key, or any key sent to an address that is not
    /// Spice Cloud, is sent as <c>Authorization: Bearer &lt;key&gt;</c>; a Spice Cloud key sent to
    /// Spice Cloud uses the Flight Basic handshake.
    /// </remarks>
    /// <param name="apiKey">The runtime API key, or a Spice Cloud key in the form 'appId|key'</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <exception cref="System.ArgumentException">Thrown when apiKey is null or whitespace.</exception>
    public SpiceClientBuilder WithApiKey(string apiKey)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(apiKey, nameof(apiKey));
#endif

        _spiceClient.AppId = AuthHeaderBuilder.GetCloudAppId(apiKey);
        _spiceClient.ApiKey = apiKey;

        return this;
    }

    /// <summary>
    /// Sets the client's flight address to default Spice Cloud address and configures authentication. 
    /// </summary>
    /// <param name="apiKey">The Spice Cloud API key in format 'appId|key'</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <exception cref="System.ArgumentException">Thrown when the apiKey is in wrong format.</exception>
    public SpiceClientBuilder WithSpiceCloud(string apiKey)
    {
        WithApiKey(apiKey);
        if (_spiceClient.AppId == null)
        {
            throw new ArgumentException("Spice Cloud apiKey must be in format 'appId|key'", nameof(apiKey));
        }

        _spiceClient.FlightAddress = SpiceDefaultConfigCloud.FlightAddress;
        _spiceClient.HttpAddress = SpiceDefaultConfigCloud.HttpAddress;
        _spiceClient.UseTls = true;
        return this;
    }

    /// <summary>
    /// Sets the client's max retries count. 
    /// </summary>
    /// <remarks>
    /// A query repeats the steps that come before its result is fetched when one of them fails
    /// with a status that may be temporary. Fetching the result is never repeated: a failure
    /// there does not say whether the runtime ran the statement.
    /// </remarks>
    /// <param name="maxRetries">Max retries for request</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <exception cref="System.ArgumentOutOfRangeException">Thrown when maxRetries is negative.</exception>
    public SpiceClientBuilder WithMaxRetries(int maxRetries)
    {
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(maxRetries);
#else
        ThrowHelper.ThrowIfNegative(maxRetries, nameof(maxRetries));
#endif
        _spiceClient.MaxRetries = maxRetries;
        return this;
    }

    /// <summary>
    /// Sets the client's user agent.
    /// </summary>
    /// <param name="userAgent">User agent string</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <remarks>
    /// The value is sent as it is on Flight and HTTP calls, in front of the SDK's own user agent.
    /// </remarks>
    /// <exception cref="System.ArgumentException">
    /// Thrown when userAgent is null or whitespace, or contains a character that cannot be sent in a
    /// header: anything but printable ASCII characters and spaces.
    /// </exception>
    public SpiceClientBuilder WithUserAgent(string userAgent)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(userAgent);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(userAgent, nameof(userAgent));
#endif
        if (!UserAgentHelper.CanBeSent(userAgent))
        {
            throw new ArgumentException(
                "The user agent contains a character that cannot be sent in a header. Use printable ASCII characters and spaces only.",
                nameof(userAgent));
        }

        _spiceClient.UserAgent = userAgent;
        return this;
    }

    /// <summary>
    /// Sets whether to use TLS for connections.
    /// </summary>
    /// <remarks>
    /// With TLS asked for, here or by configuring a TLS certificate, <see cref="Build"/> refuses an
    /// address passed to <see cref="WithFlightAddress"/> or <see cref="WithHttpAddress"/> whose
    /// scheme has no TLS, instead of connecting without it. An address that is not set stays at its
    /// local default, which has no TLS: the client is built, and the calls that would use that
    /// address throw <see cref="InvalidOperationException"/>. Set both addresses when both are used.
    /// The same holds without a TLS setting when one address is passed with a scheme that has TLS
    /// and the other is not set: the calls that would go to the default address throw. Pass the
    /// other address too, with or without TLS.
    /// </remarks>
    /// <param name="useTls">Whether to use TLS (true) or plaintext (false)</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    public SpiceClientBuilder WithTls(bool useTls = true)
    {
        _spiceClient.UseTls = useTls;
        return this;
    }

    /// <summary>
    /// Sets the paths to PEM-encoded client certificate and key files for mTLS.
    /// </summary>
    /// <remarks>
    /// The .NET Standard 2.0 build of the SDK cannot apply a client certificate:
    /// <see cref="Build"/> throws <see cref="NotSupportedException"/> there when this is set.
    /// </remarks>
    /// <param name="certFile">Path to the client certificate PEM file.</param>
    /// <param name="keyFile">Path to the client private key PEM file.</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when certFile or keyFile is null.</exception>
    /// <exception cref="System.ArgumentException">Thrown when certFile or keyFile is empty or whitespace.</exception>
    public SpiceClientBuilder WithTlsClientCertificate(string certFile, string keyFile)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(certFile);
        ArgumentException.ThrowIfNullOrWhiteSpace(keyFile);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(certFile, nameof(certFile));
        ThrowHelper.ThrowIfNullOrWhiteSpace(keyFile, nameof(keyFile));
#endif
        _spiceClient.TlsClientCertFile = certFile;
        _spiceClient.TlsClientKeyFile = keyFile;
        _spiceClient.UseTls = true;
        return this;
    }

    /// <summary>
    /// Sets the path to a PEM-encoded CA certificate file for server verification.
    /// </summary>
    /// <remarks>
    /// The CA becomes the only trust anchor for the Flight and HTTP connections: the system
    /// certificate store is not used. The server's certificate must chain to this CA and must be
    /// issued for the host in the address.
    /// The .NET Standard 2.0 build of the SDK cannot apply a custom root:
    /// <see cref="Build"/> throws <see cref="NotSupportedException"/> there when this is set.
    /// </remarks>
    /// <param name="caFile">Path to the CA certificate PEM file.</param>
    /// <returns>The current instance of <see cref="SpiceClientBuilder"/> for method chaining.</returns>
    /// <exception cref="System.ArgumentNullException">Thrown when caFile is null.</exception>
    /// <exception cref="System.ArgumentException">Thrown when caFile is empty or whitespace.</exception>
    public SpiceClientBuilder WithTlsRootCertificate(string caFile)
    {
#if NET8_0_OR_GREATER
        ArgumentException.ThrowIfNullOrWhiteSpace(caFile);
#else
        ThrowHelper.ThrowIfNullOrWhiteSpace(caFile, nameof(caFile));
#endif
        _spiceClient.TlsRootCertFile = caFile;
        _spiceClient.UseTls = true;
        return this;
    }

    /// <summary>
    /// Creates a <see cref="SpiceClient"/> from the settings the builder has now.
    /// </summary>
    /// <remarks>
    /// Each call returns a new client with its own connections. A client keeps the settings it
    /// was built with: changing the builder and building again does not change it, and disposing
    /// one client does not affect another. Dispose each client that is built.
    /// </remarks>
    /// <returns>A new <see cref="SpiceClient"/></returns>
    /// <exception cref="Spice.Errors.SpiceException">
    /// Thrown when signing in to Spice Cloud fails: with <see cref="Spice.Errors.SpiceStatus.FailedToAuthenticate"/>
    /// when the key is refused, and otherwise with the status of what went wrong, such as
    /// <see cref="Spice.Errors.SpiceStatus.Unavailable"/> when Spice Cloud cannot be reached
    /// </exception>
    /// <exception cref="System.ArgumentException">Thrown when the Flight address is not valid</exception>
    /// <exception cref="System.InvalidOperationException">
    /// Thrown when only one of the TLS client certificate and its key is configured, and when TLS
    /// is asked for while an address passed to <see cref="WithFlightAddress"/> or
    /// <see cref="WithHttpAddress"/> names a scheme without TLS
    /// </exception>
    /// <exception cref="System.NotSupportedException">
    /// Thrown by the .NET Standard 2.0 build of the SDK when a custom TLS root certificate or a TLS
    /// client certificate is configured: that build cannot apply them
    /// </exception>
    public SpiceClient Build()
    {
        var client = _spiceClient.CopySettings();
        client.Init();
        return client;
    }
}