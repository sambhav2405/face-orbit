using System.Diagnostics;
using System.IO;

namespace FaceOrbit;

/// <summary>How videos are compressed: on the NVIDIA, Intel or AMD video chip when it works, else on the processor.</summary>
public static class Video
{
    static readonly object gate = new();
    static string[] chosen;

    static readonly string[][] Hardware =
    {
        new[] { "-c:v", "h264_nvenc", "-preset", "p5", "-rc", "vbr", "-cq", "21", "-b:v", "0" },
        new[] { "-c:v", "h264_qsv", "-global_quality", "21" },
        new[] { "-c:v", "h264_amf", "-rc", "cqp", "-qp_i", "21", "-qp_p", "21" },
    };
    static readonly string[] Software = { "-c:v", "libx264", "-preset", "veryfast", "-crf", "20" };

    /// <summary>Tried once with a tiny clip: a chip that is listed may still refuse (old driver, none fitted).</summary>
    public static string[] Encoder(string ffmpeg)
    {
        lock (gate) return chosen ??= Hardware.FirstOrDefault(e => Works(ffmpeg, e)) ?? Software;
    }

    static bool Works(string ffmpeg, string[] encoder)
    {
        var start = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-loglevel", "error", "-f", "lavfi", "-i", "color=s=640x640:d=0.2", "-pix_fmt", "yuv420p" }.Concat(encoder).Concat(new[] { "-f", "null", "-" })) start.ArgumentList.Add(a);
        try
        {
            using var run = Process.Start(start);
            var error = run.StandardError.ReadToEndAsync();
            if (!run.WaitForExit(15000)) { run.Kill(); return false; }
            return run.ExitCode == 0;
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception) { return false; }
    }
}
