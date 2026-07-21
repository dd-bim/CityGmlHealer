using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace CityGmlHealer;

/// <summary>Messbare Hauptphasen eines einzelnen oder mehrerer Healer-Durchläufe.</summary>
public enum HealingPhase : byte
{
    InitialGeometry,
    SurfaceIngest,
    StitchingAndBoundaryAlignment,
    HoleClosing,
    Restitching,
    SurfaceMerge,
    CollinearCleanup,
    CoordinateRepair,
    EmbeddedAppendageMerge,
    SurfaceExport,
    SolidValidation,
}

/// <summary>
/// Instanzbasierter, thread-lokaler Messspeicher. Eine Instanz darf über viele BuildingParts hinweg
/// wiederverwendet werden; für spätere Parallelisierung verwendet jeder Worker eine eigene Instanz.
/// </summary>
public sealed class HealingMetrics
{
    private readonly long[] _elapsedTicks = new long[Enum.GetValues<HealingPhase>().Length];
    private readonly long[] _allocatedBytes = new long[Enum.GetValues<HealingPhase>().Length];
    private readonly long[] _calls = new long[Enum.GetValues<HealingPhase>().Length];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public Scope Measure(HealingPhase phase) => new(this, phase);

    public IEnumerable<HealingPhaseMeasurement> GetMeasurements()
    {
        for (int index = 0; index < _calls.Length; index++)
        {
            yield return new HealingPhaseMeasurement(
                ((HealingPhase)index).ToString(),
                _calls[index],
                Stopwatch.GetElapsedTime(0, _elapsedTicks[index]).TotalMilliseconds,
                _allocatedBytes[index]);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Add(HealingPhase phase, long startedAt, long allocatedAtStart)
    {
        int index = (int)phase;
        _elapsedTicks[index] += Stopwatch.GetTimestamp() - startedAt;
        _allocatedBytes[index] += GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart;
        _calls[index]++;
    }

    public readonly struct Scope : IDisposable
    {
        private readonly HealingMetrics? _owner;
        private readonly HealingPhase _phase;
        private readonly long _startedAt;
        private readonly long _allocatedAtStart;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Scope(HealingMetrics owner, HealingPhase phase)
        {
            _owner = owner;
            _phase = phase;
            _startedAt = Stopwatch.GetTimestamp();
            _allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void Dispose() => _owner?.Add(_phase, _startedAt, _allocatedAtStart);
    }
}

public sealed record HealingPhaseMeasurement(
    string Phase, long Calls, double ElapsedMilliseconds, long AllocatedBytes);
