using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;

namespace QRDrop;

public static class MediaCompress
{
    public const long AgentMaxBytes = 18_500_000L;

    static readonly HashSet<string> ImageExts = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff" };
    static readonly HashSet<string> VideoExts = new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mov", ".mkv", ".avi", ".webm", ".m4v", ".3gp" };

    public static string SanitizeFolderName(string raw)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new string((raw ?? "").Trim().Select(ch => invalid.Contains(ch) || ch == '/' || ch == '\\' ? ' ' : ch).ToArray());
        sb = System.Text.RegularExpressions.Regex.Replace(sb, @"\s+", " ").Trim(' ', '.');
        if (sb.Length > 48) sb = sb[..48].Trim();
        return string.IsNullOrWhiteSpace(sb) ? "Shared Files" : sb;
    }

    public static async Task<List<(string FullPath, string Name, string Rel)>> PrepareForAgentAsync(
        string[] paths,
        string rootDataDir,
        long maxBytes = AgentMaxBytes,
        string folderName = null,
        Action<string> onStatus = null)
    {
        var tmpDir = Path.Combine(rootDataDir, "agent-tmp");
        Directory.CreateDirectory(tmpDir);
        foreach (var old in Directory.GetFiles(tmpDir))
        {
            try { if (DateTime.UtcNow - File.GetCreationTimeUtc(old) > TimeSpan.FromHours(1)) File.Delete(old); } catch { }
        }

        var result = new List<(string FullPath, string Name, string Rel)>();
        var folderPrefix = string.IsNullOrWhiteSpace(folderName) ? null : SanitizeFolderName(folderName);

        foreach (var p in paths)
        {
            if (Directory.Exists(p))
            {
                var dirName = SanitizeFolderName(new DirectoryInfo(p).Name);
                var zipPath = Path.Combine(tmpDir, $"{dirName}_{DateTime.UtcNow.Ticks}.zip");
                onStatus?.Invoke($"🤖 Zipping folder {dirName}…");
                await Task.Run(() => ZipFile.CreateFromDirectory(p, zipPath, CompressionLevel.Optimal, true));
                var display = dirName + ".zip";
                result.Add((zipPath, display, folderPrefix != null ? $"{folderPrefix}/{display}" : null));
                continue;
            }
            if (!File.Exists(p)) continue;

            var info = new FileInfo(p);
            var ext = info.Extension;
            onStatus?.Invoke($"🤖 Preparing {info.Name} (<20 MB)…");

            string outFile = p;
            string outName = info.Name;

            if (ImageExts.Contains(ext))
            {
                var shrunk = await Task.Run(() => TryCompressImage(p, tmpDir, Math.Min(maxBytes, 3_500_000L)));
                if (shrunk != null) { outFile = shrunk; outName = Path.GetFileNameWithoutExtension(info.Name) + ".jpg"; }
            }
            else if (VideoExts.Contains(ext) && info.Length > maxBytes)
            {
                var shrunk = await TryCompressVideoAsync(p, tmpDir, maxBytes);
                if (shrunk != null) { outFile = shrunk; outName = Path.GetFileNameWithoutExtension(info.Name) + ".mp4"; }
                else if (info.Length > maxBytes)
                {
                    var zipped = await Task.Run(() => TryZipSingle(p, tmpDir, maxBytes));
                    if (zipped != null) { outFile = zipped; outName = info.Name + ".zip"; }
                }
            }
            else if (info.Length > maxBytes)
            {
                var zipped = await Task.Run(() => TryZipSingle(p, tmpDir, maxBytes));
                if (zipped != null) { outFile = zipped; outName = info.Name + ".zip"; }
            }

            result.Add((outFile, outName, folderPrefix != null ? $"{folderPrefix}/{outName}" : null));
        }

        return result;
    }

    static string TryCompressImage(string srcPath, string tmpDir, long targetBytes)
    {
        try
        {
            var srcLen = new FileInfo(srcPath).Length;
            if (srcLen <= targetBytes && (srcPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || srcPath.EndsWith(".jpeg", StringComparison.OrdinalIgnoreCase)))
                return null;

            using var orig = Image.FromFile(srcPath);
            int w = orig.Width, h = orig.Height;
            int maxDim = Math.Max(w, h);
            if (maxDim > 2048)
            {
                double s = 2048.0 / maxDim;
                w = Math.Max(1, (int)(w * s));
                h = Math.Max(1, (int)(h * s));
            }

            var codec = ImageCodecInfo.GetImageEncoders().FirstOrDefault(c => c.FormatID == ImageFormat.Jpeg.Guid);
            if (codec == null) return null;

            var dest = Path.Combine(tmpDir, $"ag_{DateTime.UtcNow.Ticks}_{Path.GetFileNameWithoutExtension(srcPath)}.jpg");
            for (int pass = 0; pass < 3; pass++)
            {
                int cw = pass == 0 ? w : Math.Max(360, (int)(w * Math.Pow(0.72, pass)));
                int ch = pass == 0 ? h : Math.Max(360, (int)(h * Math.Pow(0.72, pass)));
                using var bmp = new Bitmap(cw, ch);
                using (var g = Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(orig, 0, 0, cw, ch);
                }
                foreach (var q in new[] { 85L, 72L, 58L, 45L })
                {
                    using var ms = new MemoryStream();
                    using var ep = new EncoderParameters(1);
                    ep.Param[0] = new EncoderParameter(Encoder.Quality, q);
                    bmp.Save(ms, codec, ep);
                    if (ms.Length <= targetBytes)
                    {
                        if (ms.Length < srcLen || srcLen > targetBytes)
                        {
                            File.WriteAllBytes(dest, ms.ToArray());
                            return dest;
                        }
                        return null;
                    }
                }
            }
            return null;
        }
        catch { return null; }
    }

    static async Task<string> TryCompressVideoAsync(string srcPath, string tmpDir, long targetBytes)
    {
        try
        {
            double durationSec = 0;
            using (var probe = new Process())
            {
                probe.StartInfo = new ProcessStartInfo("ffprobe", $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{srcPath}\"")
                {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                if (!probe.Start()) return null;
                var txt = await probe.StandardOutput.ReadToEndAsync();
                await probe.WaitForExitAsync();
                double.TryParse(txt.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out durationSec);
            }
            if (durationSec <= 0.5) durationSec = 30;
            long videoBps = (long)((targetBytes * 0.80 * 8.0) / durationSec) - 96_000L;
            videoBps = Math.Clamp(videoBps, 320_000L, 4_000_000L);
            string scale = videoBps < 1_000_000L ? "scale='min(854,iw)':-2" : "scale='min(1280,iw)':-2";

            var dest = Path.Combine(tmpDir, $"ag_{DateTime.UtcNow.Ticks}_{Path.GetFileNameWithoutExtension(srcPath)}.mp4");
            using var ff = new Process();
            ff.StartInfo = new ProcessStartInfo("ffmpeg",
                $"-y -i \"{srcPath}\" -vf \"{scale}\" -c:v libx264 -preset fast -b:v {videoBps} -maxrate {videoBps * 3 / 2} -bufsize {videoBps * 2} -c:a aac -b:a 96k -movflags +faststart \"{dest}\"")
            {
                UseShellExecute = false, CreateNoWindow = true
            };
            if (!ff.Start()) return null;
            await ff.WaitForExitAsync();
            if (ff.ExitCode == 0 && File.Exists(dest))
            {
                var len = new FileInfo(dest).Length;
                if (len > 0 && len <= targetBytes) return dest;
            }
            if (File.Exists(dest)) File.Delete(dest);
            return null;
        }
        catch { return null; }
    }

    static string TryZipSingle(string srcPath, string tmpDir, long targetBytes)
    {
        try
        {
            var dest = Path.Combine(tmpDir, $"ag_{DateTime.UtcNow.Ticks}_{Path.GetFileName(srcPath)}.zip");
            using (var archive = ZipFile.Open(dest, ZipArchiveMode.Create))
                archive.CreateEntryFromFile(srcPath, Path.GetFileName(srcPath), CompressionLevel.Optimal);
            var len = new FileInfo(dest).Length;
            if (len > 0 && (len <= targetBytes || len < new FileInfo(srcPath).Length)) return dest;
            File.Delete(dest);
            return null;
        }
        catch { return null; }
    }
}
