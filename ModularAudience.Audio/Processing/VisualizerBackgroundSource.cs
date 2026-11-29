#nullable enable
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ModularAudience.Audio.Processing
{
    /// <summary>
    /// Background layer for the visualizer. Frames are BGRA, same as FramePacket.
    /// A solid color, a still image or an mp4/video can be used.
    /// </summary>
    public abstract class VisualizerBackgroundSource : IDisposable
    {
        public static VisualizerBackgroundSource Create(
            VisualizerOptions opt,
            int width,
            int height,
            double frameRate,
            CancellationToken ct = default)
        {
            if (opt.BackgroundKind == VisualizerBackgroundKind.Image && !string.IsNullOrWhiteSpace(opt.BackgroundPath))
            {
                return new ImageBackgroundSource(opt, width, height);
            }

            if (opt.BackgroundKind == VisualizerBackgroundKind.Video && !string.IsNullOrWhiteSpace(opt.BackgroundPath))
            {
                return new VideoBackgroundSource(opt, width, height, frameRate, ct);
            }

            return new SolidBackgroundSource(opt);
        }

        public abstract void Apply(byte[] dst, int width, int height, double timeSeconds);

        public virtual void Dispose() { }

        protected static void FillSolid(byte[] dst, int width, int height, VisualizerOptions opt)
        {
            byte b = opt.BackgroundB;
            byte g = opt.BackgroundG;
            byte r = opt.BackgroundR;
            byte a = (byte) Math.Clamp(opt.BackgroundAlpha, 0, 255);

            if (b == 0 && g == 0 && r == 0 && a == 255)
            {
                Array.Clear(dst, 0, width * height * 4);
                return;
            }

            for (int i = 0, n = width * height; i < n; i++)
            {
                int p = i * 4;
                dst[p] = b;
                dst[p + 1] = g;
                dst[p + 2] = r;
                dst[p + 3] = a;
            }
        }

        protected static void BlendScaled(
            byte[] src, int srcW, int srcH,
            byte[] dst, int dstW, int dstH,
            VisualizerBackgroundFit fit, float opacity, float dim)
        {
            if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0)
            {
                return;
            }

            float alpha = Math.Clamp(opacity, 0f, 1f) * (1f - Math.Clamp(dim, 0f, 1f));
            if (alpha <= 0f)
            {
                return;
            }

            int drawW, drawH, offsetX, offsetY;

            switch (fit)
            {
                case VisualizerBackgroundFit.Stretch:
                    drawW = dstW;
                    drawH = dstH;
                    offsetX = 0;
                    offsetY = 0;
                    break;

                case VisualizerBackgroundFit.Contain:
                {
                    float s = Math.Min(dstW / (float) srcW, dstH / (float) srcH);
                    drawW = Math.Max(1, (int) Math.Round(srcW * s));
                    drawH = Math.Max(1, (int) Math.Round(srcH * s));
                    offsetX = (dstW - drawW) / 2;
                    offsetY = (dstH - drawH) / 2;
                    break;
                }

                case VisualizerBackgroundFit.Tile:
                    drawW = srcW;
                    drawH = srcH;
                    for (int y = 0; y < dstH; y += srcH)
                    {
                        for (int x = 0; x < dstW; x += srcW)
                        {
                            BlendRegion(src, srcW, srcH, dst, dstW, dstH, x, y, srcW, srcH, alpha);
                        }
                    }
                    return;

                default: // Cover
                {
                    float s = Math.Max(dstW / (float) srcW, dstH / (float) srcH);
                    drawW = Math.Max(1, (int) Math.Round(srcW * s));
                    drawH = Math.Max(1, (int) Math.Round(srcH * s));
                    offsetX = (dstW - drawW) / 2;
                    offsetY = (dstH - drawH) / 2;
                    break;
                }
            }

            BlendRegion(src, srcW, srcH, dst, dstW, dstH, offsetX, offsetY, drawW, drawH, alpha);
        }

        private static void BlendRegion(
            byte[] src, int srcW, int srcH,
            byte[] dst, int dstW, int dstH,
            int offsetX, int offsetY, int drawW, int drawH, float alpha)
        {
            for (int y = 0; y < drawH; y++)
            {
                int dy = offsetY + y;
                if (dy < 0 || dy >= dstH)
                {
                    continue;
                }

                int sy = Math.Clamp((int) ((long) y * srcH / drawH), 0, srcH - 1);
                int srcRow = sy * srcW * 4;
                int dstRow = dy * dstW * 4;

                for (int x = 0; x < drawW; x++)
                {
                    int dx = offsetX + x;
                    if (dx < 0 || dx >= dstW)
                    {
                        continue;
                    }

                    int sx = Math.Clamp((int) ((long) x * srcW / drawW), 0, srcW - 1);
                    int si = srcRow + sx * 4;
                    int di = dstRow + dx * 4;

                    if (alpha >= 0.999f)
                    {
                        dst[di] = src[si];
                        dst[di + 1] = src[si + 1];
                        dst[di + 2] = src[si + 2];
                        dst[di + 3] = 255;
                    }
                    else
                    {
                        dst[di] = (byte) (dst[di] + (src[si] - dst[di]) * alpha);
                        dst[di + 1] = (byte) (dst[di + 1] + (src[si + 1] - dst[di + 1]) * alpha);
                        dst[di + 2] = (byte) (dst[di + 2] + (src[si + 2] - dst[di + 2]) * alpha);
                        dst[di + 3] = 255;
                    }
                }
            }
        }

        protected static byte[] BitmapToBgra(Bitmap bitmap)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            var buffer = new byte[w * h * 4];

            var data = bitmap.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int stride = Math.Abs(data.Stride);
                IntPtr start = data.Scan0;
                if (data.Stride < 0)
                {
                    start = IntPtr.Add(start, (h - 1) * data.Stride);
                }

                for (int y = 0; y < h; y++)
                {
                    Marshal.Copy(IntPtr.Add(start, y * data.Stride), buffer, y * w * 4, w * 4);
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            // Format32bppArgb is stored as B,G,R,A in memory on Windows,
            // which is exactly the FramePacket layout. No channel swap needed.
            return buffer;
        }

        private sealed class SolidBackgroundSource : VisualizerBackgroundSource
        {
            private readonly VisualizerOptions _opt;

            public SolidBackgroundSource(VisualizerOptions opt) => this._opt = opt;

            public override void Apply(byte[] dst, int width, int height, double timeSeconds)
                => FillSolid(dst, width, height, this._opt);
        }

        private sealed class ImageBackgroundSource : VisualizerBackgroundSource
        {
            private readonly VisualizerOptions _opt;
            private readonly byte[] _pixels;
            private readonly int _width;
            private readonly int _height;

            public ImageBackgroundSource(VisualizerOptions opt, int width, int height)
            {
                this._opt = opt;
                using var image = Image.FromFile(opt.BackgroundPath!);
                using var bitmap = image as Bitmap ?? new Bitmap(image);
                this._width = bitmap.Width;
                this._height = bitmap.Height;
                this._pixels = BitmapToBgra(bitmap);
                _ = width;
                _ = height;
            }

            public override void Apply(byte[] dst, int width, int height, double timeSeconds)
            {
                FillSolid(dst, width, height, this._opt);
                BlendScaled(this._pixels, this._width, this._height, dst, width, height,
                    this._opt.BackgroundFit, this._opt.BackgroundOpacity, this._opt.BackgroundDim);
            }
        }

        /// <summary>
        /// Decodes the video once into small JPEG frames via ffmpeg (sequential),
        /// then allows random access by visualizer time for parallel rendering.
        /// </summary>
        private sealed class VideoBackgroundSource : VisualizerBackgroundSource
        {
            private readonly VisualizerOptions _opt;
            private readonly string _tempDir;
            private readonly int _frameCount;
            private readonly double _sourceFps;
            private readonly int _frameW;
            private readonly int _frameH;
            private int _cachedIndex = -1;
            private byte[]? _cachedPixels;
            private readonly object _sync = new();

            public VideoBackgroundSource(
                VisualizerOptions opt, int width, int height, double frameRate, CancellationToken ct)
            {
                this._opt = opt;
                this._tempDir = Path.Combine(Path.GetTempPath(), "ModularAudience_VisBg_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(this._tempDir);

                // Keep the cache small: 640x360 @ 15 fps is plenty for a background layer.
                this._frameW = Math.Min(640, Math.Max(64, width));
                this._frameH = Math.Min(360, Math.Max(64, height));
                this._sourceFps = Math.Min(15.0, Math.Max(1.0, frameRate));
                _ = height;

                string ffmpeg = FindFfmpeg()
                    ?? throw new InvalidOperationException("No ffmpeg.exe found for video background decoding.");

                string pattern = Path.Combine(this._tempDir, "frame_%06d.jpg");
                string vf = $"fps={this._sourceFps:0.###},scale={this._frameW}:{this._frameH}:force_original_aspect_ratio=increase,crop={this._frameW}:{this._frameH}";
                string args = $"-hide_banner -loglevel error -nostdin -ss {Math.Max(0, opt.BackgroundStartSeconds):0.###} " +
                              $"-i \"{opt.BackgroundPath}\" -vf \"{vf}\" -q:v 5 -f image2 \"{pattern}\"";

                using var process = new Process
                {
                    StartInfo = new ProcessStartInfo
                    {
                        FileName = ffmpeg,
                        Arguments = args,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true
                    }
                };
                process.Start();
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit(ct.CanBeCanceled ? int.MaxValue : 120_000);

                if (process.ExitCode != 0)
                {
                    throw new InvalidOperationException($"ffmpeg video background decode failed: {error}");
                }

                this._frameCount = Directory.GetFiles(this._tempDir, "frame_*.jpg").Length;
                if (this._frameCount == 0)
                {
                    throw new InvalidOperationException("Video background produced no frames.");
                }
            }

            public override void Apply(byte[] dst, int width, int height, double timeSeconds)
            {
                FillSolid(dst, width, height, this._opt);

                double localTime = timeSeconds - Math.Max(0, this._opt.BackgroundStartSeconds);
                int index = (int) Math.Floor(localTime * this._sourceFps);
                if (index < 0)
                {
                    index = 0;
                }

                if (this._opt.BackgroundLoop)
                {
                    index %= this._frameCount;
                }
                else
                {
                    index = Math.Min(index, this._frameCount - 1);
                }

                string path = Path.Combine(this._tempDir, $"frame_{index + 1:000000}.jpg");
                if (!File.Exists(path))
                {
                    return;
                }

                // Frames are rendered in parallel; serialize access to the
                // single decoded frame cache and to the shared blend buffer.
                lock (this._sync)
                {
                    if (index != this._cachedIndex || this._cachedPixels is null)
                    {
                        using var image = Image.FromFile(path);
                        using var bitmap = image as Bitmap ?? new Bitmap(image);
                        this._cachedPixels = BitmapToBgra(bitmap);
                        this._cachedIndex = index;
                    }

                    BlendScaled(this._cachedPixels, this._frameW, this._frameH, dst, width, height,
                        this._opt.BackgroundFit, this._opt.BackgroundOpacity, this._opt.BackgroundDim);
                }
            }

            public override void Dispose()
            {
                try { Directory.Delete(this._tempDir, recursive: true); } catch { }
            }

            private static string? FindFfmpeg()
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                string ytdlpBin = Path.Combine(appData, "ModularAudience", "binaries_ytdlp");
                if (Directory.Exists(ytdlpBin))
                {
                    var found = Directory.GetFiles(ytdlpBin, "ffmpeg*.exe", SearchOption.AllDirectories);
                    if (found.Length > 0)
                    {
                        return found[0];
                    }
                }

                string appDir = AppContext.BaseDirectory;
                foreach (string candidate in Directory.GetFiles(appDir, "ffmpeg*.exe", SearchOption.AllDirectories))
                {
                    return candidate;
                }

                string? pathEnv = Environment.GetEnvironmentVariable("PATH");
                if (string.IsNullOrWhiteSpace(pathEnv))
                {
                    return null;
                }

                foreach (string dir in pathEnv.Split(Path.PathSeparator))
                {
                    try
                    {
                        string candidate = Path.Combine(dir, "ffmpeg.exe");
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                    catch { }
                }

                return null;
            }
        }
    }
}
