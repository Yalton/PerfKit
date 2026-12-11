# PerfKit (Godot C# addon)

Frame-time and performance telemetry for Godot 4 / C#: a per-frame delta-time
accumulator, an avg-fps / 1%-low-fps report, and an opt-in CSV export.
Dependency-free — only `using Godot` / `System`.

## Files

| File | Role |
|------|------|
| `PerfMonitor.cs` | `PerfMonitor : Node` — the autoload. Static accumulator (`StartCapture`/`StopCapture`/`DumpReport`/`Clear`) plus `[Export] CsvPath` / `WriteCsv()`. |
| `Log.cs` | Minimal `GD.Print`/`PushWarning`/`PushError` shim, tagged `[PerfKit]`. `WriteCsv()` calls `Log.Warning` when `CsvPath` can't be opened — the only call site, but it exists, so the shim ships (unlike NetClockKit/RngKit/CrashKit, which correctly omit it because nothing in them logs). |

## Install

```bash
git submodule add git@repo.billbert.co:artifactory/PerfKit.git addons/PerfKit
```

Submodule only: do not copy or edit the kit's files. If you already committed the
folder inline, `git rm -r --cached addons/PerfKit` first; `git submodule add`
refuses a path that is already in the index.

## Wiring

Register the autoload in `project.godot`:

```ini
[autoload]
PerfMonitor="*res://addons/PerfKit/PerfMonitor.cs"
```

Then capture frames around whatever you want to measure:

```csharp
using Godot;
using PerfKit;

public partial class Benchmark : Node
{
    public override async void _Ready()
    {
        PerfMonitor.StartCapture();   // the autoload already printed "[PerfKit] live"
        await ToSignal(GetTree().CreateTimer(5.0), SceneTreeTimer.SignalName.Timeout);
        PerfMonitor.StopCapture();
        GD.Print(PerfMonitor.DumpReport());
    }
}
```

Running the game prints `[PerfKit] live` once, when the autoload enters the
tree.

## Setup

1. Install the submodule (see Install).
2. Register the autoload **script-first** (a single `Node`, no scene):
   ```ini
   [autoload]
   PerfMonitor="*res://addons/PerfKit/PerfMonitor.cs"
   ```
3. Drive it from C# via `PerfMonitor.Instance` / the static methods, or from
   GDScript via the snake_case aliases below.

## API

```csharp
using PerfKit;

PerfMonitor.StartCapture();     // clears prior history, begins accumulating
// ... let frames run ...
PerfMonitor.StopCapture();      // stop without clearing — DumpReport still works

string report = PerfMonitor.DumpReport();   // avg fps + 1%-low fps + pass/fail gate
PerfMonitor.Clear();                        // stop and clear all samples

// CSV export — opt-in only, default CsvPath is "":
PerfMonitor.Instance.CsvPath = "user://my_session.csv";
PerfMonitor.Instance.WriteCsv();
```

GDScript callers use the snake_case aliases retained on the instance:
`start_capture()`, `stop_capture()`, `dump_report()`, `clear()`. `CsvPath` /
`WriteCsv()` are exposed as normal Inspector/C# members — GDScript can still
reach them (`PerfMonitor.CsvPath = "..."`, `PerfMonitor.WriteCsv()`) since
they're plain C# members on the autoload node, no alias needed.

### 1%-low, not average

`DumpReport()` reports **1%-low fps**, not just an average: the fps of the
worst (longest) 1% of accumulated frame-time samples. An average hides
exactly the frames a player notices — a handful of stalls barely move a mean
over a long capture, but they're what reads as a hitch. Samples are sorted
ascending, reversed to longest-first, and the fps of the worst 1% (minimum 1
sample) is computed as `count / sum(worst-1%-frame-times)`.

### CSV schema

`WriteCsv()` writes nothing and returns quietly when `CsvPath` is empty (the
default — a module that writes files uninvited is a bad guest). When set, it
opens `CsvPath` with `FileAccess.Open(CsvPath, FileAccess.ModeFlags.Write)`
and writes a header row followed by one row per accumulated sample, all
comma-separated, all numbers formatted with
`System.Globalization.CultureInfo.InvariantCulture` (a comma decimal
separator on a non-English locale would otherwise corrupt the file):

```
tick_seconds,fps,process_ms,physics_process_ms,memory_static_bytes,object_count,node_count,render_objects_in_frame,frame_ms
```

`frame_ms` is the directly-measured frame delta (`delta * 1000`) at the
sampling tick — the column to trust. `process_ms`
(`Performance.TimeProcess`) has been observed to diverge from real frame
time on at least one shipped project (reporting ~48 ms while frames actually
ran ~18 ms) and should be treated as a diagnostic, not the render budget.

## Porting caveats

This module is a merge of two sources, not a straight copy:

- The accumulator and 1%-low statistic come from sundering's
  `Autoload/PerfMonitor.cs` — a pure static accumulator with zero couplings.
  Nothing needed cutting from it.
- The CSV schema (the 9 columns above, the header row, the `frame_ms`
  column and its header comment) comes from UntitledSpaceGame's
  `Scripts/Debug/PerfTelemetryCapture.cs`. That file sampled once per second
  on its own timer and wrote straight to a fixed `user://perf-session-*.csv`
  path; this module instead samples once per accumulated frame (the same
  cadence `_frameDeltas` already uses) and writes only on an explicit
  `WriteCsv()` call to a caller-supplied `CsvPath`.
- Astracide's `Autoload/DevConsoleManager/PerformanceLogger.cs` was *not*
  ported from. It couples to `DebugLogger.Instance` and `GameManager.Instance`
  and hardcodes two `user://` paths. Its 1 Hz streaming timer and its 5 s
  scene-object snapshot are both useful ideas but both add coupling beyond
  this module's scope — if a host project wants either, it belongs in the
  host, wrapped around this module's static API, not inside it.

`CsvPath` defaults to `""`, so the module writes nothing until a host opts
in — no hardcoded `res://` or `user://` path lives in this module.

**`_samples`/`_frameDeltas` grow unbounded while capturing — there is no
ring buffer or cap.** Every `_Process` frame appends one `Sample` (9
`double` fields, 72 bytes) plus one `float` to `_frameDeltas` (4 bytes): 76
bytes/frame. At 60 fps that's roughly 4.5 KB/s, ~270 KB/minute (~0.27
MB/minute) — modest for a short capture, but capture is a manual
Start/Stop pair with no built-in duration limit, so a host that forgets to
call `StopCapture()`/`Clear()` (e.g. leaves it running for a long soak
test or an entire play session) will grow both lists for as long as
capture stays on. `StartCapture()` and `Clear()` both reset the lists, so
the fix is simply to stop or clear capture when you're done with it.
