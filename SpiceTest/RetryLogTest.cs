using System.Diagnostics;
using Spice;
using Spice.Errors;

namespace SpiceTest;

[NonParallelizable]
public class RetryLogTest
{
    private sealed class RecordingListener : TraceListener
    {
        public List<string> Warnings { get; } = new List<string>();

        public override void TraceEvent(TraceEventCache? eventCache, string source, TraceEventType eventType, int id, string? message)
        {
            if (eventType == TraceEventType.Warning && message != null)
            {
                lock (Warnings)
                {
                    Warnings.Add(message);
                }
            }
        }

        public override void Write(string? message)
        {
        }

        public override void WriteLine(string? message)
        {
        }
    }

    [Test]
    public void ARetriedQuery_ReportsTheRetryToTrace_AndWritesNothingToStandardOutput()
    {
        var listener = new RecordingListener();
        var standardOutput = Console.Out;
        var standardError = Console.Error;
        using var writtenToOutput = new StringWriter();
        using var writtenToError = new StringWriter();
        Trace.Listeners.Add(listener);
        Console.SetOut(writtenToOutput);
        Console.SetError(writtenToError);
        try
        {
            using var client = new SpiceClientBuilder()
                .WithFlightAddress("grpc://127.0.0.1:1")
                .WithMaxRetries(1)
                .Build();

            Assert.ThrowsAsync<SpiceException>(async () => await client.SqlAsync("SELECT 1"));
        }
        finally
        {
            Console.SetOut(standardOutput);
            Console.SetError(standardError);
            Trace.Listeners.Remove(listener);
        }

        Assert.Multiple(() =>
        {
            Assert.That(writtenToOutput.ToString(), Is.Empty, "standard output");
            Assert.That(writtenToError.ToString(), Is.Empty, "standard error");
            Assert.That(listener.Warnings, Has.Count.EqualTo(1));
            Assert.That(listener.Warnings.FirstOrDefault(), Does.StartWith("Flight request failed. Waiting 00:00:01.5000000 before next retry. Retry attempt 1."));
        });
    }
}
