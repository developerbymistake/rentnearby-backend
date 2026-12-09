using Microsoft.Extensions.Options;
using RentNearBy.Core.Interfaces.Face;
using RentNearBy.Core.Models;
using RentNearBy.Core.Models.Face;

namespace RentNearBy.Infrastructure.Services.FaceWorker;

// Stage stub for staging load runs and the face-bench fake mode (Face:Worker:Runner=fake, refused in Production). It sleeps (so it measures the loop, not the CPU),
// fails and rejects at the configured rates and passes the rest. It reads no picture and holds nothing.
public sealed class FakeFaceStageRunner(IOptions<FaceWorkerOptions> options, Func<double>? random = null) : IFaceStageRunner
{
    public static readonly IReadOnlyList<string> Stages = ["decode", "quality", "detect", "spoof", "embed", "match"];
    private readonly Func<double> _random = random ?? Random.Shared.NextDouble;

    public async Task<FaceStageOutcome> RunAsync(FaceWorkItem item, IFaceStageClock clock, CancellationToken ct)
    {
        var o = options.Value;
        var each = TimeSpan.FromMilliseconds(Math.Max(0, o.FakeLatencyMilliseconds) / (double)Stages.Count);
        foreach (var stage in Stages)
            using (clock.Stage(stage))
                if (each > TimeSpan.Zero) await Task.Delay(each, ct);
        if (o.FakeFailureRate > 0 && _random() < o.FakeFailureRate) throw new InvalidOperationException("Injected stage failure.");
        if (o.FakeRejectRate > 0 && _random() < o.FakeRejectRate)
            return new FaceStageOutcome.Rejected(FaceCheckStates.AutoRejected, FaceReasonCodes.NoMatch, "fake");
        return new FaceStageOutcome.Passed(new FacePassData(0.9f, 0.95f, true, "fake", false, null, new byte[512],
            item.FramePaths.Take(3).ToArray(), "fake"));
    }
}
