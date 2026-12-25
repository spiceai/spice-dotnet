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

using System.Runtime.InteropServices;
using Apache.Arrow.Adbc;
using NUnit.Framework;
using Spice.Adbc;

namespace SpiceTest;

/// <summary>
/// Loading the Go-based ADBC FlightSQL driver adds SA_ONSTACK to the .NET runtime's thread
/// activation signal (SIGRTMIN) handler. The handler then runs on the small alternate signal
/// stack, overflows it during a GC suspension, and the process dies with SIGSEGV. About one
/// process in ten crashed when a large Flight stream followed a parameterized query.
/// </summary>
[TestFixture]
public class GoSignalStackFixTest
{
    [Test]
    public void Test_LoadingDriver_LeavesActivationSignalOffAlternateStack()
    {
        if (!GoSignalStackFix.IsSupported)
        {
            Assert.Ignore("Only Linux x64/arm64 uses a signal to suspend threads for the GC.");
        }

        using var client = new SpiceAdbcClient("grpc://127.0.0.1:1", 0, null, null, null, false);
        try
        {
            client.InitializeIfNeeded();
        }
        catch (AdbcException)
        {
            // Nothing listens on the port. The driver is loaded either way, which is all this needs.
        }
        catch (FileNotFoundException) when (RuntimeInformation.OSArchitecture == Architecture.Arm64)
        {
            // The package ships no linux-arm64 driver, so there is nothing to load and nothing
            // to fix. A missing driver on any other architecture still fails the test.
            Assert.Ignore("The package ships no native ADBC FlightSQL driver for linux-arm64.");
        }

        var flags = GoSignalStackFix.GetActivationSignalFlags();

        Assert.That(flags, Is.Not.Null, "could not read the SIGRTMIN handler flags");
        Assert.That(flags!.Value & GoSignalStackFix.SaOnStack, Is.EqualTo(0),
            $"SIGRTMIN handler flags 0x{flags.Value:x} still have SA_ONSTACK after loading the driver");
    }
}
