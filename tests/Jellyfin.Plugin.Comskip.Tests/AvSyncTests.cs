using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.Comskip.Cutting;
using Jellyfin.Plugin.Comskip.Data;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Xunit.Abstractions;

namespace Jellyfin.Plugin.Comskip.Tests;

/// <summary>
/// Measures audio/video sync after a cut. The show portions flash a white frame and beep at the same
/// instant every 5 seconds; ads are grey and silent. Breaks deliberately do not fall on keyframes,
/// as in real broadcasts. After cutting, the audio is decoded the way players and Jellyfin's
/// transcoder do (samples played back to back, so any audio gap collapses), and every beep must
/// still land on its flash. The recording carries two audio tracks, as many broadcasts do.
/// </summary>
public class AvSyncTests : IDisposable
{
    private const double MaxOffsetSeconds = 0.12;

    private readonly ITestOutputHelper _out;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "comskip-sync-" + Guid.NewGuid().ToString("N"));

    public AvSyncTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_dir);
    }

    public static TheoryData<string, string, string> Formats => new()
    {
        { "h264_aac_gop4s", "-c:v libx264 -preset ultrafast -g 120 -keyint_min 120 -sc_threshold 0", "-c:a aac -b:a 128k" },
        { "mpeg2_ac3_gop1s", "-c:v mpeg2video -b:v 3M -g 30 -sc_threshold 1000000000", "-c:a ac3" },
    };

    [Theory]
    [MemberData(nameof(Formats))]
    public async Task BeepsStayOnFlashesAfterCut(string name, string videoArgs, string audioArgs)
    {
        // show 62.3 | ad 31.4 | show 47.9 | ad 20.6 | show 40.0
        var plan = new (bool Ad, double Seconds)[] { (false, 62.3), (true, 31.4), (false, 47.9), (true, 20.6), (false, 40.0) };
        var input = Path.Combine(_dir, name + ".ts");
        MakeRecording(input, plan, videoArgs, audioArgs);

        var source = Offsets(input);
        // Sanity check of the test recording itself (the ad edges give the detector a few false pairs).
        var sourceBad = source.Count(o => Math.Abs(o) >= MaxOffsetSeconds);
        _out.WriteLine($"source: {source.Count} markers, {sourceBad} unpaired at ad edges");
        Assert.True(source.Count >= 25 && sourceBad <= 4, "test recording itself is out of sync");

        var breaks = new List<CommercialBreak> { new() { Start = 62.3, End = 93.7 }, new() { Start = 141.6, End = 162.2 } };
        var cutter = new TsCutter(NullLogger.Instance);
        var duration = await cutter.ProbeDurationAsync("ffprobe", input, CancellationToken.None);
        var keeps = TsCutter.ComputeKeepSegments(breaks, duration!.Value);
        var output = Path.Combine(_dir, name + ".cut.ts");
        var result = await cutter.CutAsync("ffmpeg", "ffprobe", input, keeps, Path.Combine(_dir, name + "-work"), output, false, CancellationToken.None);
        Assert.True(result.Success, result.Error);

        var offsets = Offsets(output);
        _out.WriteLine($"cut: {offsets.Count} markers; offsets {string.Join(", ", offsets.Select(o => o.ToString("0.000", CultureInfo.InvariantCulture)))}");
        Assert.True(offsets.Count >= 25, $"only {offsets.Count} markers found");

        // The direct cause of drift: holes in the audio timeline at the joins.
        foreach (var track in new[] { "a:0", "a:1" })
        {
            var gaps = AudioGaps(output, track);
            _out.WriteLine($"{track} gaps: {string.Join(", ", gaps.Select(g => $"{g.At:0.00}s:{g.Seconds * 1000:0}ms"))}");
            if (gaps.Count > 0)
            {
                Assert.Fail($"{track} has {gaps.Count} gap(s) in its timeline, largest {gaps.Max(g => g.Seconds) * 1000:0} ms");
            }
        }

        // No marker may be off, except at most two right at a join, where the leftover keyframe of
        // the removed break confuses the flash detector (present in the uncut file's ad edges too).
        var bad = offsets.Count(o => Math.Abs(o) >= MaxOffsetSeconds);
        Assert.True(bad <= 2, $"{bad} markers out of sync (max {offsets.Max(Math.Abs):0.000}s)");

        // And no drift building up from the first joins to the last.
        var drift = offsets.TakeLast(5).Average() - offsets.Take(5).Average();
        _out.WriteLine($"drift first-to-last {drift:0.000}s");
        Assert.True(Math.Abs(drift) < 0.04, $"audio drifted {drift:0.000}s over the recording");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    private static void MakeRecording(string path, (bool Ad, double Seconds)[] plan, string videoArgs, string audioArgs)
    {
        var args = new List<string> { "-hide_banner", "-v", "error", "-y" };
        var filter = new System.Text.StringBuilder();
        for (var i = 0; i < plan.Length; i++)
        {
            var (ad, s) = plan[i];
            var d = s.ToString("0.###", CultureInfo.InvariantCulture);
            var video = ad
                ? $"color=c=gray:s=640x360:r=30000/1001:d={d}"
                : $"color=c=black:s=640x360:r=30000/1001:d={d},drawbox=c=white:t=fill:enable='lt(mod(t\\,5)\\,0.1)'";
            var audio = ad
                ? $"sine=f=440:sample_rate=48000:d={d},volume=0"
                : $"sine=f=1000:sample_rate=48000:d={d},volume=volume='if(lt(mod(t\\,5)\\,0.1)\\,1\\,0)':eval=frame";
            args.AddRange(["-f", "lavfi", "-i", video, "-f", "lavfi", "-i", audio]);
            filter.Append(CultureInfo.InvariantCulture, $"[{2 * i}:v][{(2 * i) + 1}:a]");
        }

        filter.Append(CultureInfo.InvariantCulture, $"concat=n={plan.Length}:v=1:a=1[v][a]");
        args.AddRange(["-filter_complex", filter.ToString() + ";[a]asplit=2[a1][a2]", "-map", "[v]", "-map", "[a1]", "-map", "[a2]"]);
        args.AddRange(videoArgs.Split(' '));
        args.AddRange(audioArgs.Split(' '));
        args.AddRange(["-f", "mpegts", path]);
        var (code, _, err) = Run("ffmpeg", args);
        Assert.True(code == 0, err);
    }

    /// <summary>Beep time minus nearest flash time, for every flash.</summary>
    private List<double> Offsets(string path)
    {
        // Flash = end of a black stretch in the decoded video.
        var (_, _, vErr) = Run("ffmpeg", ["-hide_banner", "-nostats", "-i", path, "-an", "-vf", "blackdetect=d=0.5:pix_th=0.10", "-f", "null", "-"]);
        var flashes = Regex.Matches(vErr, @"black_end:\s*([0-9.]+)").Select(m => Parse(m.Groups[1].Value)).ToList();

        // Beep = end of a silent stretch, measured on audio decoded to plain PCM: samples back to back,
        // exactly what a player or a transcode does with gaps in the audio timestamps.
        var wav = path + ".wav";
        var (code, _, aErr) = Run("ffmpeg", ["-hide_banner", "-v", "error", "-y", "-i", path, "-vn", "-ac", "1", "-f", "wav", wav]);
        Assert.True(code == 0, aErr);
        var (_, _, sErr) = Run("ffmpeg", ["-hide_banner", "-nostats", "-i", wav, "-af", "silencedetect=n=-30dB:d=0.5", "-f", "null", "-"]);
        var beeps = Regex.Matches(sErr, @"silence_end:\s*([0-9.]+)").Select(m => Parse(m.Groups[1].Value)).ToList();

        // Both measured from the start of each stream's own data; align on the first marker of the file.
        var videoStart = StreamStart(path, "v:0");
        var audioStart = StreamStart(path, "a:0");
        _out.WriteLine($"{Path.GetFileName(path)}: video starts {videoStart:0.000}, audio starts {audioStart:0.000}, flashes {flashes.Count}, beeps {beeps.Count}");

        var offsets = new List<double>();
        foreach (var f in flashes)
        {
            var flashAt = f + videoStart;
            if (beeps.Count == 0)
            {
                break;
            }

            var beepAt = beeps.MinBy(b => Math.Abs(b + audioStart - flashAt)) + audioStart;
            if (Math.Abs(beepAt - flashAt) < 2.4)
            {
                offsets.Add(beepAt - flashAt);
            }
        }

        return offsets;
    }

    /// <summary>Start time of a stream relative to the file's start, i.e. where a player begins it.</summary>
    private static double StreamStart(string path, string stream)
    {
        var (_, fmt, _) = Run("ffprobe", ["-v", "error", "-show_entries", "format=start_time", "-of", "json", path]);
        var (_, st, _) = Run("ffprobe", ["-v", "error", "-select_streams", stream, "-show_entries", "stream=start_time", "-of", "json", path]);
        using var f = System.Text.Json.JsonDocument.Parse(fmt);
        using var s = System.Text.Json.JsonDocument.Parse(st);
        return Parse(s.RootElement.GetProperty("streams")[0].GetProperty("start_time").GetString()!)
            - Parse(f.RootElement.GetProperty("format").GetProperty("start_time").GetString()!);
    }

    /// <summary>Holes of 10 ms or more between consecutive audio packets.</summary>
    private static List<(double At, double Seconds)> AudioGaps(string path, string stream)
    {
        var (_, json, _) = Run("ffprobe", ["-v", "error", "-select_streams", stream, "-show_entries", "packet=pts_time,duration_time", "-of", "json", path]);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var packets = doc.RootElement.GetProperty("packets").EnumerateArray()
            .Where(p => p.TryGetProperty("pts_time", out _) && p.TryGetProperty("duration_time", out _))
            .Select(p => (Pts: Parse(p.GetProperty("pts_time").GetString()!), Dur: Parse(p.GetProperty("duration_time").GetString()!)))
            .OrderBy(p => p.Pts)
            .ToList();
        var gaps = new List<(double, double)>();
        for (var i = 1; i < packets.Count; i++)
        {
            var gap = packets[i].Pts - (packets[i - 1].Pts + packets[i - 1].Dur);
            if (gap >= 0.010)
            {
                gaps.Add((packets[i].Pts, gap));
            }
        }

        return gaps;
    }

    private static double Parse(string s) => double.Parse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static (int Code, string Stdout, string Stderr) Run(string file, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        p.WaitForExit();
        return (p.ExitCode, stdout.Result, stderr.Result);
    }
}
