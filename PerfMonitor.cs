using Godot;
using System;
using System.Collections.Generic;
using System.Globalization;

namespace PerfKit;

/// <summary>
/// Frame-time telemetry: accumulates per-frame delta-time samples and computes
/// avg fps + 1%-low fps over the active capture window.
///
/// <para>
/// 1%-low is the statistic that matters for stutter: it is the fps of the worst
/// (longest) 1% of frames, not an average. An average hides exactly the frames
/// players notice — a handful of long stalls barely move a mean over a long
/// capture, but they are what a player perceives as a hitch.
/// </para>
///
/// <para>Pure static accumulator — no Get/Set/Call against typed C# classes, no
/// dependency beyond <c>using Godot</c> / <c>System</c>.</para>
///
/// <para>snake_case aliases (<see cref="start_capture"/>, <see cref="stop_capture"/>,
/// <see cref="dump_report"/>, <see cref="clear"/>) are retained so GDScript callers
/// can drive this module without a C# binding.</para>
/// </summary>
public partial class PerfMonitor : Node
{
    /// <summary>One accumulated per-frame sample, laid out to match the CSV schema below.</summary>
    private readonly struct Sample
    {
        public readonly double TickSeconds;
        public readonly double Fps;
        public readonly double ProcessMs;
        public readonly double PhysicsProcessMs;
        public readonly double MemoryStaticBytes;
        public readonly double ObjectCount;
        public readonly double NodeCount;
        public readonly double RenderObjectsInFrame;
        public readonly double FrameMs;

        public Sample(double tickSeconds, double fps, double processMs, double physicsProcessMs,
            double memoryStaticBytes, double objectCount, double nodeCount,
            double renderObjectsInFrame, double frameMs)
        {
            TickSeconds = tickSeconds;
            Fps = fps;
            ProcessMs = processMs;
            PhysicsProcessMs = physicsProcessMs;
            MemoryStaticBytes = memoryStaticBytes;
            ObjectCount = objectCount;
            NodeCount = nodeCount;
            RenderObjectsInFrame = renderObjectsInFrame;
            FrameMs = frameMs;
        }
    }

    private static readonly List<float> _frameDeltas = new();
    private static readonly List<Sample> _samples = new();
    private static bool _capturing = false;
    private static double _elapsedSeconds = 0.0;

    public static PerfMonitor Instance { get; private set; } = null!;

    public override void _EnterTree()
    {
        Instance = this;
        GD.Print("[PerfKit] live");
    }

    public override void _ExitTree()
    {
        if (Instance == this) Instance = null!;
    }

    public override void _Process(double delta)
    {
        if (!_capturing)
            return;

        _frameDeltas.Add((float)delta);
        _elapsedSeconds += delta;

        // Sampled once per frame at the same cadence as _frameDeltas — one CSV
        // row per accumulated sample, no separate 1 Hz timer.
        _samples.Add(new Sample(
            tickSeconds: _elapsedSeconds,
            fps: Performance.GetMonitor(Performance.Monitor.TimeFps),
            processMs: Performance.GetMonitor(Performance.Monitor.TimeProcess) * 1000.0,
            physicsProcessMs: Performance.GetMonitor(Performance.Monitor.TimePhysicsProcess) * 1000.0,
            memoryStaticBytes: Performance.GetMonitor(Performance.Monitor.MemoryStatic),
            objectCount: Performance.GetMonitor(Performance.Monitor.ObjectCount),
            nodeCount: Performance.GetMonitor(Performance.Monitor.ObjectNodeCount),
            renderObjectsInFrame: Performance.GetMonitor(Performance.Monitor.RenderTotalObjectsInFrame),
            frameMs: delta * 1000.0));
    }

    /// <summary>Begin accumulating frame-time samples. Clears prior history.</summary>
    public static void StartCapture()
    {
        _frameDeltas.Clear();
        _samples.Clear();
        _elapsedSeconds = 0.0;
        _capturing = true;
    }

    /// <summary>Stop accumulating without clearing (allows deferred dump).</summary>
    public static void StopCapture() => _capturing = false;

    /// <summary>
    /// Compute avg fps and 1%-low fps from accumulated samples.
    /// 1%-low = fps of the worst 1% of frames (longest frame times).
    /// Sort ascending, reverse to get longest-first, take top 1%, fps = count / sum.
    /// </summary>
    public static string DumpReport()
    {
        if (_frameDeltas.Count == 0)
            return "PerfMonitor: no samples — call StartCapture(), let frames run, then DumpReport().";

        // Avg fps: total frames / total elapsed seconds
        float totalSeconds = 0f;
        foreach (var d in _frameDeltas) totalSeconds += d;
        float avgFps = _frameDeltas.Count / totalSeconds;

        // 1%-low: take the worst (longest) 1% of frame-time samples; fps of THAT set
        var sorted = new List<float>(_frameDeltas);
        sorted.Sort();       // ascending: shortest frame time first
        sorted.Reverse();    // now longest frame time first (worst frames)
        int onePercentCount = Math.Max(1, (int)(_frameDeltas.Count * 0.01f));
        float worstTotal = 0f;
        for (int i = 0; i < onePercentCount; i++) worstTotal += sorted[i];
        float onePercentLow = onePercentCount / worstTotal;  // fps, not ms

        bool avgPass = avgFps >= 60f;
        bool lowPass = onePercentLow >= 45f;

        return $"PerfMonitor: {_frameDeltas.Count} frames over {totalSeconds:F1}s\n"
             + $"Avg fps:    {avgFps:F1}   [{(avgPass ? "PASS" : "FAIL")} >=60]\n"
             + $"1%-low fps: {onePercentLow:F1}   [{(lowPass ? "PASS" : "FAIL")} >=45]\n"
             + $"Gate:       {(avgPass && lowPass ? "PASS" : "FAIL")}";
    }

    /// <summary>Stop capture and clear all samples.</summary>
    public static void Clear()
    {
        _frameDeltas.Clear();
        _samples.Clear();
        _elapsedSeconds = 0.0;
        _capturing = false;
    }

    /// <summary>
    /// Where <see cref="WriteCsv"/> writes. Empty string disables CSV output.
    /// Default is empty: a module that writes files uninvited is a bad guest.
    /// </summary>
    [Export] public string CsvPath { get; set; } = "";

    // CSV header:
    //   tick_seconds,fps,process_ms,physics_process_ms,memory_static_bytes,
    //   object_count,node_count,render_objects_in_frame,frame_ms
    //
    // frame_ms is the directly-measured frame delta (delta*1000) at the sampling
    // tick. This is the AUTHORITATIVE render-budget metric — the process_ms column
    // (Performance.TimeProcess) has been observed to diverge from real frame time
    // on at least one shipped project and is only a diagnostic there. frame_ms is
    // the column to trust.

    /// <summary>
    /// Writes the accumulated samples as CSV to <see cref="CsvPath"/>. Writes
    /// nothing and returns quietly when <see cref="CsvPath"/> is empty. Every
    /// numeric field is formatted with <see cref="CultureInfo.InvariantCulture"/>
    /// so a comma decimal separator on a non-English locale cannot corrupt the file.
    /// </summary>
    public void WriteCsv()
    {
        if (string.IsNullOrEmpty(CsvPath))
            return;

        using var file = FileAccess.Open(CsvPath, FileAccess.ModeFlags.Write);
        if (file == null)
        {
            Log.Warning("PerfMonitor", $"Could not open {CsvPath} — CSV not written.");
            return;
        }

        file.StoreLine("tick_seconds,fps,process_ms,physics_process_ms,memory_static_bytes," +
                        "object_count,node_count,render_objects_in_frame,frame_ms");

        foreach (var s in _samples)
        {
            file.StoreLine(string.Join(",",
                s.TickSeconds.ToString("F3", CultureInfo.InvariantCulture),
                s.Fps.ToString("F2", CultureInfo.InvariantCulture),
                s.ProcessMs.ToString("F4", CultureInfo.InvariantCulture),
                s.PhysicsProcessMs.ToString("F4", CultureInfo.InvariantCulture),
                s.MemoryStaticBytes.ToString("F0", CultureInfo.InvariantCulture),
                s.ObjectCount.ToString("F0", CultureInfo.InvariantCulture),
                s.NodeCount.ToString("F0", CultureInfo.InvariantCulture),
                s.RenderObjectsInFrame.ToString("F0", CultureInfo.InvariantCulture),
                s.FrameMs.ToString("F4", CultureInfo.InvariantCulture)));
        }
    }

    // snake_case aliases for GDScript callers
#pragma warning disable IDE1006
    public void start_capture() => StartCapture();
    public void stop_capture() => StopCapture();
    public string dump_report() => DumpReport();
    public void clear() => Clear();
#pragma warning restore IDE1006
}
