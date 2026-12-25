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

// The custom TLS root is only applied on NET8_0_OR_GREATER (see the guards around the call
// sites in SpiceFlightClient and SpiceHttpClient).
#if NET8_0_OR_GREATER
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Spice.Common;

/// <summary>
/// Validates the certificate of a server when the client is configured with its own root
/// certificate. The Flight channel and the HTTP client both use it.
/// </summary>
internal static class CustomRootCertificateValidator
{
    /// <summary>
    /// Decides whether to accept the certificate a server presented.
    /// </summary>
    /// <param name="root">The root certificate the client was configured with</param>
    /// <param name="certificate">The certificate the server presented</param>
    /// <param name="chain">The chain the platform built for it</param>
    /// <param name="errors">What the platform's own validation found</param>
    /// <returns>True when the certificate is accepted</returns>
    internal static bool Validate(
        X509Certificate2 root, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        if (errors == SslPolicyErrors.None) return true;

        // The configured root can vouch for the chain only. A certificate for another host,
        // or a missing one, is refused whatever it chains to.
        if (errors != SslPolicyErrors.RemoteCertificateChainErrors) return false;
        if (certificate == null || chain == null) return false;

        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.CustomTrustStore.Add(root);
        return chain.Build(new X509Certificate2(certificate));
    }
}
#endif
