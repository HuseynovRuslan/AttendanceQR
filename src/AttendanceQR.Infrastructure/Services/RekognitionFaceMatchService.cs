using System.Diagnostics;
using Amazon.Rekognition;
using Amazon.Rekognition.Model;
using Amazon.Runtime;
using AttendanceQR.Domain.Enums;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AttendanceQR.Infrastructure.Services;

public sealed class RekognitionFaceMatchService : IFaceMatchService
{
    private readonly IAmazonRekognition _reko;
    private readonly RekognitionOptions _options;
    private readonly ILogger<RekognitionFaceMatchService> _logger;
    private readonly FaceMatchCircuit _circuit;

    public RekognitionFaceMatchService(IAmazonRekognition reko, IOptions<RekognitionOptions> options,
        ILogger<RekognitionFaceMatchService> logger, FaceMatchCircuit circuit)
    {
        _reko = reko;
        _options = options.Value;
        _logger = logger;
        // Required, not defaulted (Faza 1.1 review, N4): a circuit made per scope would never open.
        _circuit = circuit;
    }

    public bool Enabled => !string.IsNullOrWhiteSpace(_options.AccessKey) && !string.IsNullOrWhiteSpace(_options.SecretKey);

    public async Task<int> DetectFaceCountAsync(byte[] photoBytes, CancellationToken ct = default)
    {
        if (!Enabled) return -1;
        // AWS failing: «unknown» at once. A network blip must never accuse someone of hiding their face, and an outage
        // must never hold the scan screen up (FaceMatchCircuit).
        if (!_circuit.TryEnter(out var probe)) return -1;
        var started = Stopwatch.GetTimestamp();

        try
        {
            using var stream = new MemoryStream(photoBytes, writable: false);
            var resp = await _reko.DetectFacesAsync(new DetectFacesRequest
            {
                Image = new Image { Bytes = stream },
                // Default attributes only: the count is all this call is for, and asking for the rest
                // costs more and takes longer while someone waits at the scanner.
                Attributes = new List<string> { "DEFAULT" },
            }, ct);
            Answered();
            return resp.FaceDetails?.Count ?? 0;
        }
        catch (InvalidParameterException)
        {
            // An answer about this photo (Faza 1.1 review, N1) — as for CompareFaces, never a failure of AWS.
            Answered();
            return -1;
        }
        catch (Exception ex) when (IsAboutThisPhoto(ex))
        {
            // AWS answered — about this photo (too big, not an image). The service itself works.
            Answered();
            _logger.LogWarning(ex, "Face match: DetectFaces refused this photo");
            return -1;
        }
        catch (Exception ex)
        {
            Failed(ex, "DetectFaces", ct, probe, started);
            return -1;
        }
    }

    public async Task<FaceMatchOutcome> CompareAsync(byte[] referenceBytes, byte[] checkInBytes, CancellationToken ct = default)
    {
        if (!Enabled)
            return new FaceMatchOutcome(0, 0, FaceMatchStatus.NotChecked);
        // AWS failing: the same Error a failed call gives, without the call and without the wait (FaceMatchCircuit).
        if (!_circuit.TryEnter(out var probe))
            return new FaceMatchOutcome(0, 0, FaceMatchStatus.Error);
        var started = Stopwatch.GetTimestamp();

        try
        {
            using var refStream = new MemoryStream(referenceBytes, writable: false);
            using var chkStream = new MemoryStream(checkInBytes, writable: false);
            var resp = await _reko.CompareFacesAsync(new CompareFacesRequest
            {
                SourceImage = new Image { Bytes = refStream },
                TargetImage = new Image { Bytes = chkStream },
                SimilarityThreshold = 0F, // return everything; we bucket by our own threshold
            }, ct);
            Answered();

            // Faces detected in the check-in (target) = matched + unmatched.
            var faceCount = (resp.FaceMatches?.Count ?? 0) + (resp.UnmatchedFaces?.Count ?? 0);
            var best = resp.FaceMatches is { Count: > 0 } matches ? matches.Max(m => m.Similarity ?? 0f) : 0f;
            var score = (int)Math.Round(best);

            var status = faceCount == 0 ? FaceMatchStatus.NoFace
                : faceCount > 1 ? FaceMatchStatus.MultiFace
                : score >= _options.SimilarityThreshold ? FaceMatchStatus.Ok
                : FaceMatchStatus.Mismatch;

            return new FaceMatchOutcome(score, faceCount, status);
        }
        catch (InvalidParameterException)
        {
            // Rekognition throws this when it finds no face in the source (reference) or target photo — an answer.
            Answered();
            return new FaceMatchOutcome(0, 0, FaceMatchStatus.NoFace);
        }
        catch (Exception ex) when (IsAboutThisPhoto(ex))
        {
            Answered();
            _logger.LogWarning(ex, "Face match: CompareFaces refused this photo");
            return new FaceMatchOutcome(0, 0, FaceMatchStatus.Error);
        }
        catch (Exception ex)
        {
            Failed(ex, "CompareFaces", ct, probe, started);
            return new FaceMatchOutcome(0, 0, FaceMatchStatus.Error);
        }
    }

    /// <summary>Refusals about the photo itself, not about AWS: the service is working.</summary>
    private static bool IsAboutThisPhoto(Exception ex) =>
        ex is ImageTooLargeException or InvalidImageFormatException;

    private void Answered()
    {
        if (_circuit.Succeeded())
            _logger.LogWarning("Face match: AWS Rekognition answers again — face checks resumed");
    }

    /// <summary>
    /// A failure of AWS itself — a rejected key, an exhausted account, throttling, a 5xx, a timeout, no network. Logged
    /// with its stack once, when a run of failures starts, and as an ERROR when the circuit opens; the calls in between
    /// add a short line each, not a stack trace per scan.
    /// </summary>
    private void Failed(Exception ex, string call, CancellationToken ct, bool probe, long started)
    {
        // The caller gave up (a closed request, the QR-less scan's 6 s budget). Before AWS had been given our own
        // time-out that says nothing about AWS. After it, it does: AWS did not answer in the time a healthy call takes,
        // which is how a HANGING AWS shows itself to a caller in a hurry (Faza 1.1 review, F2) — counted, or every QR-less
        // check-in would go on waiting out its budget while AWS hangs.
        if (ct.IsCancellationRequested && ex is OperationCanceledException
            && Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(_options.TimeoutSeconds))
        {
            _circuit.Abandoned(probe);
            return;
        }
        var (opened, pause, inARow) = _circuit.Failed(probe);
        var code = ex is AmazonServiceException ase
            ? $"{ase.ErrorCode} (HTTP {(int)ase.StatusCode})"
            : ex.GetType().Name;
        if (opened)
            _logger.LogError(ex,
                "Face match: AWS Rekognition failing — {InARow} {Call} calls in a row ({Code}); face checks paused for {Pause}. Check the AWS key, account and credit.",
                inARow, call, code, pause);
        else if (inARow == 1)
            _logger.LogWarning(ex, "Face match: {Call} failed ({Code})", call, code);
        else
            _logger.LogWarning("Face match: {Call} failed again ({Code}), {InARow} in a row", call, code, inARow);
    }
}
