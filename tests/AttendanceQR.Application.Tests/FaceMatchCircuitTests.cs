using System.Net;
using Amazon;
using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Amazon.Runtime;
using AttendanceQR.Domain.Enums;
using AttendanceQR.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace AttendanceQR.Application.Tests;

/// <summary>
/// Faza 1.1: AWS failing must never slow a scan down nor flood the log. From 28.11 to 05.12.2026 every Rekognition call
/// failed («The security token included in the request is invalid»), and every one of them still went out, was waited
/// on, and logged a stack trace. The circuit stops the calls after five failures in a row and lets one through now and
/// then; «no face in this photo» and a refused photo are answers, not failures.
/// </summary>
public class FaceMatchCircuitTests
{
    private sealed class ManualClock(DateTime utcNow) : TimeProvider
    {
        public DateTime Now { get; set; } = utcNow;
        public override DateTimeOffset GetUtcNow() => new(Now, TimeSpan.Zero);
    }

    /// <summary>Rekognition that answers with whatever the test scripts — no network.</summary>
    private sealed class ScriptedRekognition() : AmazonRekognitionClient(new BasicAWSCredentials("k", "s"), RegionEndpoint.USEast1)
    {
        public int Calls { get; private set; }
        public Func<Exception?> Next { get; set; } = () => null;
        /// <summary>AWS hangs: the call never answers until its caller gives up.</summary>
        public bool Hang { get; set; }

        public override async Task<CompareFacesResponse> CompareFacesAsync(CompareFacesRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Hang) await Task.Delay(Timeout.Infinite, cancellationToken);
            if (Next() is { } ex) throw ex;
            return new CompareFacesResponse
            {
                FaceMatches = [new CompareFacesMatch { Similarity = 99f, Face = new ComparedFace() }],
                UnmatchedFaces = [],
            };
        }

        public override Task<DetectFacesResponse> DetectFacesAsync(DetectFacesRequest request, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Next() is { } ex) throw ex;
            return Task.FromResult(new DetectFacesResponse { FaceDetails = [new FaceDetail()] });
        }
    }

    private static AmazonRekognitionException InvalidToken() =>
        new("The security token included in the request is invalid.", ErrorType.Sender, "UnrecognizedClientException", "req", HttpStatusCode.BadRequest);

    private static RekognitionFaceMatchService Service(ScriptedRekognition reko, FaceMatchCircuit circuit, int timeoutSeconds = 5) =>
        new(reko, Options.Create(new RekognitionOptions { AccessKey = "a", SecretKey = "b", TimeoutSeconds = timeoutSeconds }),
            NullLogger<RekognitionFaceMatchService>.Instance, circuit);

    // ─── Faza 1.1 review: a HANGING AWS, and probes taken by callers in a hurry ──────────────────────────

    [Fact]
    public async Task A_caller_giving_up_after_our_own_time_out_counts_as_aws_failing()
    {
        // AWS hangs (no fast 4xx). A QR-less check-in gives up after its budget, which is longer than our own time-out:
        // that is AWS not answering in the time a healthy call takes, and it must count, or every such check-in keeps
        // waiting out its budget while AWS hangs.
        var circuit = new FaceMatchCircuit();
        var reko = new ScriptedRekognition { Hang = true };
        var face = Service(reko, circuit, timeoutSeconds: 1);

        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo, budget.Token)).Status);
        }

        Assert.True(circuit.IsOpen);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo)).Status);
        Assert.True(watch.ElapsedMilliseconds < 100, $"an open circuit answered after {watch.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task A_probe_whose_caller_gave_up_early_waits_another_pause_instead_of_passing_the_probe_on()
    {
        var clock = new ManualClock(new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));
        var circuit = new FaceMatchCircuit(clock);
        var reko = new ScriptedRekognition { Next = InvalidToken };
        var face = Service(reko, circuit);
        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
            await face.CompareAsync(Photo, Photo);

        clock.Now += FaceMatchCircuit.FirstPause;
        using (var gaveUp = new CancellationTokenSource())
        {
            gaveUp.Cancel();
            reko.Next = () => new OperationCanceledException();
            await face.CompareAsync(Photo, Photo, gaveUp.Token);   // took the probe, gave up at once: no verdict
        }
        var afterProbe = reko.Calls;

        reko.Next = () => null;
        await face.CompareAsync(Photo, Photo);                    // the next caller does NOT get the probe
        Assert.Equal(afterProbe, reko.Calls);
        clock.Now += FaceMatchCircuit.FirstPause;
        Assert.Equal(FaceMatchStatus.Ok, (await face.CompareAsync(Photo, Photo)).Status);   // one pause later, it does
        Assert.False(circuit.IsOpen);
    }

    [Fact]
    public async Task DetectFaces_refusing_a_photo_is_an_answer_not_a_failure()
    {
        var circuit = new FaceMatchCircuit();
        var reko = new ScriptedRekognition { Next = () => new InvalidParameterException("Request has invalid parameters") };
        var face = Service(reko, circuit);

        for (var i = 0; i < 10; i++)
            Assert.Equal(-1, await face.DetectFaceCountAsync(Photo));

        Assert.False(circuit.IsOpen);
        Assert.Equal(10, reko.Calls);
    }

    private static readonly byte[] Photo = [1, 2, 3];

    [Fact]
    public async Task Five_failures_in_a_row_stop_the_calls_and_the_answer_comes_at_once()
    {
        var clock = new ManualClock(new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));
        var circuit = new FaceMatchCircuit(clock);
        var reko = new ScriptedRekognition { Next = InvalidToken };
        var face = Service(reko, circuit);

        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
            Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo)).Status);
        Assert.True(circuit.IsOpen);

        // The next hundred scans of the morning: no call reaches AWS, each gets its Error at once.
        for (var i = 0; i < 100; i++)
            Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo)).Status);
        Assert.Equal(-1, await face.DetectFaceCountAsync(Photo));
        Assert.Equal(FaceMatchCircuit.OpenAfter, reko.Calls);
    }

    [Fact]
    public async Task After_the_pause_one_call_goes_through_and_a_success_resumes_face_checks()
    {
        var clock = new ManualClock(new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));
        var circuit = new FaceMatchCircuit(clock);
        var reko = new ScriptedRekognition { Next = InvalidToken };
        var face = Service(reko, circuit);
        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
            await face.CompareAsync(Photo, Photo);

        clock.Now += FaceMatchCircuit.FirstPause;
        reko.Next = () => null;                       // the new key is in
        var probe = await face.CompareAsync(Photo, Photo);

        Assert.Equal(FaceMatchStatus.Ok, probe.Status);
        Assert.False(circuit.IsOpen);
        Assert.Equal(FaceMatchStatus.Ok, (await face.CompareAsync(Photo, Photo)).Status);
        Assert.Equal(FaceMatchCircuit.OpenAfter + 2, reko.Calls);
    }

    [Fact]
    public async Task A_failed_probe_doubles_the_pause_up_to_the_longest()
    {
        var clock = new ManualClock(new DateTime(2026, 12, 5, 8, 0, 0, DateTimeKind.Utc));
        var circuit = new FaceMatchCircuit(clock);
        var reko = new ScriptedRekognition { Next = InvalidToken };
        var face = Service(reko, circuit);
        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
            await face.CompareAsync(Photo, Photo);

        var pause = FaceMatchCircuit.FirstPause;
        for (var round = 0; round < 8; round++)
        {
            clock.Now += pause;
            var before = reko.Calls;
            await face.CompareAsync(Photo, Photo);               // the probe fails
            Assert.Equal(before + 1, reko.Calls);
            pause = TimeSpan.FromTicks(Math.Min(pause.Ticks * 2, FaceMatchCircuit.LongestPause.Ticks));
            clock.Now += pause - TimeSpan.FromSeconds(1);
            await face.CompareAsync(Photo, Photo);               // still inside the new pause: skipped
            Assert.Equal(before + 1, reko.Calls);
            clock.Now += TimeSpan.FromSeconds(1) - pause;         // back to the probe's moment for the next round
        }
        Assert.Equal(FaceMatchCircuit.LongestPause, pause);
    }

    [Fact]
    public async Task No_face_and_a_refused_photo_are_answers_not_failures()
    {
        var circuit = new FaceMatchCircuit();
        var reko = new ScriptedRekognition();
        var face = Service(reko, circuit);

        reko.Next = () => new InvalidParameterException("There are no faces in the image.");
        for (var i = 0; i < 10; i++)
            Assert.Equal(FaceMatchStatus.NoFace, (await face.CompareAsync(Photo, Photo)).Status);
        reko.Next = () => new ImageTooLargeException("Image size is too large.");
        for (var i = 0; i < 10; i++)
            Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo)).Status);

        Assert.False(circuit.IsOpen);
        Assert.Equal(20, reko.Calls);
    }

    [Fact]
    public async Task A_caller_giving_up_is_not_counted_against_aws()
    {
        var circuit = new FaceMatchCircuit();
        var reko = new ScriptedRekognition { Next = () => new OperationCanceledException() };
        var face = Service(reko, circuit);
        using var gaveUp = new CancellationTokenSource();
        gaveUp.Cancel();

        for (var i = 0; i < 10; i++)
            Assert.Equal(FaceMatchStatus.Error, (await face.CompareAsync(Photo, Photo, gaveUp.Token)).Status);

        Assert.False(circuit.IsOpen);
    }

    [Fact]
    public async Task A_timeout_of_our_own_counts_as_aws_failing()
    {
        // The client's own 5 s timeout surfaces as a cancellation the CALLER did not ask for: that is AWS being slow.
        var circuit = new FaceMatchCircuit();
        var reko = new ScriptedRekognition { Next = () => new TaskCanceledException("timed out") };
        var face = Service(reko, circuit);

        for (var i = 0; i < FaceMatchCircuit.OpenAfter; i++)
            await face.CompareAsync(Photo, Photo);

        Assert.True(circuit.IsOpen);
    }
}
