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

using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Spice.Common;

namespace SpiceTest;

/// <summary>
/// What the SDK accepts as a server certificate when the client is configured with its own
/// root certificate: a certificate that chains to that root and is for the host the client
/// connects to, and nothing else. The platform's verdict on the chain does not count, because
/// the platform judges it against the system trust store.
/// </summary>
[TestFixture]
public class CustomRootCertificateValidatorTest
{
    [TestCase(SslPolicyErrors.None)]
    [TestCase(SslPolicyErrors.RemoteCertificateChainErrors)]
    public void ACertificateFromTheConfiguredRoot_IsAccepted(SslPolicyErrors platformVerdict)
    {
        using var pki = new TestPki();
        using var chain = NewChain();

        Assert.That(
            CustomRootCertificateValidator.Validate(pki.CaCert, pki.ServerCert, chain, platformVerdict),
            Is.True);
    }

    // SslPolicyErrors.None is what the platform reports for a certificate that the system
    // trust store vouches for. With a custom root configured, that root is the only trust
    // anchor, so such a certificate is refused unless it also chains to the configured root.
    [TestCase(SslPolicyErrors.None)]
    [TestCase(SslPolicyErrors.RemoteCertificateChainErrors)]
    public void ACertificateFromAnotherRoot_IsRefused_WhateverThePlatformSaysAboutItsChain(SslPolicyErrors platformVerdict)
    {
        using var configured = new TestPki();
        using var other = new TestPki();
        using var chain = NewChain();

        Assert.That(
            CustomRootCertificateValidator.Validate(configured.CaCert, other.ServerCert, chain, platformVerdict),
            Is.False);
    }

    [TestCase(SslPolicyErrors.RemoteCertificateNameMismatch)]
    [TestCase(SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateChainErrors)]
    public void ACertificateForAnotherHost_IsRefused_EvenFromTheConfiguredRoot(SslPolicyErrors platformVerdict)
    {
        using var pki = new TestPki();
        using var chain = NewChain();

        Assert.That(
            CustomRootCertificateValidator.Validate(pki.CaCert, pki.ServerCert, chain, platformVerdict),
            Is.False);
    }

    [Test]
    public void AMissingCertificate_IsRefused()
    {
        using var pki = new TestPki();
        using var chain = NewChain();

        Assert.Multiple(() =>
        {
            Assert.That(
                CustomRootCertificateValidator.Validate(
                    pki.CaCert, null, chain, SslPolicyErrors.RemoteCertificateNotAvailable),
                Is.False);
            Assert.That(
                CustomRootCertificateValidator.Validate(pki.CaCert, null, chain, SslPolicyErrors.None),
                Is.False);
            Assert.That(
                CustomRootCertificateValidator.Validate(pki.CaCert, pki.ServerCert, null, SslPolicyErrors.None),
                Is.False);
        });
    }

    /// <summary>
    /// A chain as the TLS stack hands it to the callback by default: revocation is not checked.
    /// </summary>
    private static X509Chain NewChain()
    {
        var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        return chain;
    }
}
