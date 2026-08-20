using CityGmlElements.Elements;
using CityGmlHealer;

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace citygml2sqlite;

/// <summary>
/// Grobphasen eines Batchlaufs. ACHTUNG: <see cref="ReadCityGml"/>, <see cref="Healing"/> und
/// <see cref="SqliteWrite"/> laufen in der ueberlappenden Pipeline GLEICHZEITIG, und <c>Healing</c>
/// summiert ueber alle Heiler-Threads. Die Phasenzeiten addieren sich deshalb nicht mehr zur
/// Wall-Zeit des Laufs -- sie geben an, wie viel Arbeit je Stufe anfaellt, nicht wie lange der Lauf
/// darauf gewartet hat. Die tatsaechliche Laufzeit steht in <c>Runtime.ElapsedMilliseconds</c>.
/// </summary>
internal enum BatchPhase : byte
{
    Cleanup,
    DatabaseSetup,
    DatabaseFinalize,
    ReadCityGml,
    SourceObjExport,
    Healing,
    HealedObjExport,
    SqliteWrite,
}

internal sealed class RunMetrics
{
    private readonly long _startedAt = Stopwatch.GetTimestamp();
    private readonly long _allocatedAtStart = GC.GetTotalAllocatedBytes(precise: true);
    private readonly TimeSpan _cpuAtStart = GetCpuTime();
    private readonly int[] _collectionsAtStart = [GC.CollectionCount(0), GC.CollectionCount(1), GC.CollectionCount(2)];
    private readonly long[] _elapsedTicks = new long[Enum.GetValues<BatchPhase>().Length];
    private readonly long[] _allocatedBytes = new long[Enum.GetValues<BatchPhase>().Length];
    private readonly long[] _calls = new long[Enum.GetValues<BatchPhase>().Length];
    private readonly Dictionary<(string Phase, string Reason), long> _healingFailures = [];

    public CityGmlHealer.HealingMetrics Healing { get; } = new();

    public long GmlFiles;
    public long InputGmlBytes;
    public long FailedGmlFiles;
    public long Buildings;
    public long InputBuildingParts;
    public long InputSurfaces;
    public long InputPoints;
    // Primaere Erfolgs-/Fehlermetrik seit der Building-weiten Heilung: ein Building heilt als Ganzes
    // oder scheitert als Ganzes (siehe Healer.Heal). HealedInputBuildingParts/FailedInputBuildingParts
    // bleiben als abgeleitete, informative Summen der jeweils betroffenen Eingabe-BuildingParts
    // erhalten, sind aber nicht mehr die Erfolgsmetrik selbst.
    public long HealedBuildings;
    public long FailedBuildings;
    public long HealedInputBuildingParts;
    public long FailedInputBuildingParts;
    public long OutputSolids;
    public long SourceObjFiles;
    public long HealedObjFiles { get; set; }

    public Scope Measure(BatchPhase phase) => new(this, phase);

    public void RecordFile(long bytes)
    {
        GmlFiles++;
        InputGmlBytes += bytes;
    }

    public void RecordBuilding(Building building)
    {
        Buildings++;
        InputBuildingParts += building.BuildingParts.Length;
        foreach (var part in building.BuildingParts)
        {
            InputSurfaces += part.Surfaces.Length;
            InputPoints += part.Points.Length;
        }
    }

    public void RecordHealingFailure(HealingResult result)
    {
        string phase = result.FailedPhase?.ToString() ?? "InputValidation";
        string reason = result.Issues.SelectMany(static issue => issue.Parameters)
            .FirstOrDefault(static parameter => parameter.Name == "reason")?.Value
            ?? result.Status.ToString();
        var key = (phase, reason);
        _healingFailures.TryGetValue(key, out long count);
        _healingFailures[key] = count + 1;
    }


    public void Write(string path, BenchmarkSettings settings, string databasePath)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        using var process = Process.GetCurrentProcess();
        var report = new BenchmarkReport(
            DateTimeOffset.Now,
            settings,
            new RuntimeMeasurement(
                Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds,
                (process.TotalProcessorTime - _cpuAtStart).TotalMilliseconds,
                process.PeakWorkingSet64,
                GC.GetTotalAllocatedBytes(precise: true) - _allocatedAtStart,
                GC.CollectionCount(0) - _collectionsAtStart[0],
                GC.CollectionCount(1) - _collectionsAtStart[1],
                GC.CollectionCount(2) - _collectionsAtStart[2]),
            new EnvironmentMeasurement(
                RuntimeInformation.FrameworkDescription,
                RuntimeInformation.OSDescription,
                RuntimeInformation.ProcessArchitecture.ToString(),
                Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown",
                Environment.ProcessorCount,
                GCSettings.IsServerGC,
                typeof(RunMetrics).Assembly.GetName().Version?.ToString() ?? "unknown",
                typeof(RunMetrics).Assembly.ManifestModule.ModuleVersionId.ToString("D")),
            new WorkloadMeasurement(
                GmlFiles, InputGmlBytes, FailedGmlFiles,
                Buildings, HealedBuildings, FailedBuildings,
                InputBuildingParts, InputSurfaces, InputPoints,
                HealedInputBuildingParts, FailedInputBuildingParts, OutputSolids,
                SourceObjFiles, HealedObjFiles,
                File.Exists(databasePath) ? new FileInfo(databasePath).Length : 0),
            GetBatchMeasurements(),
            [.. Healing.GetMeasurements()],
            [.. _healingFailures
                .OrderBy(static item => item.Key.Phase, StringComparer.Ordinal)
                .ThenBy(static item => item.Key.Reason, StringComparer.Ordinal)
                .Select(static item => new HealingFailureMeasurement(
                    item.Key.Phase, item.Key.Reason, item.Value))]);

        using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
        JsonSerializer.Serialize(stream, report, MetricsJsonContext.Default.BenchmarkReport);
    }

    private BatchPhaseMeasurement[] GetBatchMeasurements()
    {
        var result = new BatchPhaseMeasurement[_calls.Length];
        for (int index = 0; index < result.Length; index++)
        {
            result[index] = new BatchPhaseMeasurement(
                ((BatchPhase)index).ToString(),
                _calls[index],
                Stopwatch.GetElapsedTime(0, _elapsedTicks[index]).TotalMilliseconds,
                _allocatedBytes[index]);
        }
        return result;
    }

    private static TimeSpan GetCpuTime()
    {
        using var process = Process.GetCurrentProcess();
        return process.TotalProcessorTime;
    }

    /// <summary>
    /// Interlocked, weil die drei Pipelinestufen ihre Phasen GLEICHZEITIG messen: der XML-Reader misst
    /// <see cref="BatchPhase.ReadCityGml"/> auf dem Lesethread, jeder Heiler-Thread misst
    /// <see cref="BatchPhase.Healing"/> und der Schreiber misst <see cref="BatchPhase.SqliteWrite"/>.
    /// Die Allokationszaehlung bleibt korrekt, da sie je Thread erhoben und nur die Differenz addiert
    /// wird.
    /// </summary>
    private void Add(BatchPhase phase, long startedAt, long allocatedAtStart)
    {
        int index = (int)phase;
        Interlocked.Add(ref _elapsedTicks[index], Stopwatch.GetTimestamp() - startedAt);
        Interlocked.Add(ref _allocatedBytes[index],
            GC.GetAllocatedBytesForCurrentThread() - allocatedAtStart);
        Interlocked.Increment(ref _calls[index]);
    }

    internal readonly struct Scope : IDisposable
    {
        private readonly RunMetrics? _owner;
        private readonly BatchPhase _phase;
        private readonly long _startedAt;
        private readonly long _allocatedAtStart;

        internal Scope(RunMetrics owner, BatchPhase phase)
        {
            _owner = owner;
            _phase = phase;
            _startedAt = Stopwatch.GetTimestamp();
            _allocatedAtStart = GC.GetAllocatedBytesForCurrentThread();
        }

        public void Dispose() => _owner?.Add(_phase, _startedAt, _allocatedAtStart);
    }
}

internal sealed record BenchmarkSettings(
    string InputDirectory, string Configuration, int Decimals,
    double PointThreshold, double PlaneThreshold, string[] BuildingFunctions);

internal sealed record BenchmarkReport(
    DateTimeOffset CreatedAt,
    BenchmarkSettings Settings,
    RuntimeMeasurement Runtime,
    EnvironmentMeasurement Environment,
    WorkloadMeasurement Workload,
    BatchPhaseMeasurement[] BatchPhases,
    CityGmlHealer.HealingPhaseMeasurement[] HealingPhases,
    HealingFailureMeasurement[] HealingFailures);

internal sealed record RuntimeMeasurement(
    double ElapsedMilliseconds, double CpuMilliseconds, long PeakWorkingSetBytes,
    long AllocatedBytes, int Gen0Collections, int Gen1Collections, int Gen2Collections);

internal sealed record EnvironmentMeasurement(
    string Framework, string OperatingSystem, string ProcessArchitecture,
    string ProcessorIdentifier, int ProcessorCount, bool ServerGarbageCollector,
    string ApplicationVersion, string BinaryModuleVersionId);

internal sealed record WorkloadMeasurement(
    long GmlFiles, long InputGmlBytes, long FailedGmlFiles,
    long Buildings, long HealedBuildings, long FailedBuildings,
    long InputBuildingParts, long InputSurfaces, long InputPoints,
    long HealedInputBuildingParts, long FailedInputBuildingParts, long OutputSolids,
    long SourceObjFiles, long HealedObjFiles, long DatabaseBytes);

internal sealed record BatchPhaseMeasurement(
    string Phase, long Calls, double ElapsedMilliseconds, long AllocatedBytes);

internal sealed record HealingFailureMeasurement(string Phase, string Reason, long Count);

[JsonSerializable(typeof(BenchmarkReport))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal partial class MetricsJsonContext : JsonSerializerContext;
