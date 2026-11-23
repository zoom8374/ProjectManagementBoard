using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MailTool.Ocr
{
    /// <summary>One recognized text line with its box in the (scaled) image's pixels.</summary>
    public sealed record OcrLine(string Text, double X, double Y, double W, double H);

    /// <summary>
    /// Text recognition with the OCR engine built into Windows 10/11 (Windows.Media.Ocr). It is called through Windows PowerShell
    /// 5.1, which can use WinRT types directly, so the tool needs no packages and no Windows-SDK target framework. Korean is used
    /// when its OCR language component is installed (Windows Korean edition has it); otherwise the user-profile languages.
    /// </summary>
    internal static class WindowsOcr
    {
        public sealed class OcrUnavailableException : Exception
        {
            public OcrUnavailableException(string message) : base(message) { }
        }

        // Pattern used by Windows PowerShell OCR scripts: load the WinRT types, then wait on IAsyncOperation<T> through AsTask.
        private const string Script = @"
param([string]$ImagePath, [string]$Lang = 'ko')
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.Encoding]::UTF8
try {
  Add-Type -AssemblyName System.Runtime.WindowsRuntime
  $null = [Windows.Storage.StorageFile, Windows.Storage, ContentType = WindowsRuntime]
  $null = [Windows.Storage.Streams.IRandomAccessStream, Windows.Storage.Streams, ContentType = WindowsRuntime]
  $null = [Windows.Media.Ocr.OcrEngine, Windows.Foundation, ContentType = WindowsRuntime]
  $null = [Windows.Graphics.Imaging.BitmapDecoder, Windows.Graphics, ContentType = WindowsRuntime]
  $null = [Windows.Globalization.Language, Windows.Globalization, ContentType = WindowsRuntime]
  $asTask = ([System.WindowsRuntimeSystemExtensions].GetMethods() | Where-Object {
      $_.Name -eq 'AsTask' -and $_.GetParameters().Count -eq 1 -and $_.GetParameters()[0].ParameterType.Name -eq 'IAsyncOperation`1' })[0]
  function Await($op, [Type]$type) {
    $t = $asTask.MakeGenericMethod($type).Invoke($null, @($op))
    $null = $t.Wait(-1)
    $t.Result
  }
  $language = New-Object Windows.Globalization.Language($Lang)
  if ([Windows.Media.Ocr.OcrEngine]::IsLanguageSupported($language)) { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromLanguage($language) }
  else { $engine = [Windows.Media.Ocr.OcrEngine]::TryCreateFromUserProfileLanguages() }
  if ($null -eq $engine) { '{""error"":""no-engine""}'; exit 0 }
  $file = Await ([Windows.Storage.StorageFile]::GetFileFromPathAsync($ImagePath)) ([Windows.Storage.StorageFile])
  $stream = Await ($file.OpenAsync([Windows.Storage.FileAccessMode]::Read)) ([Windows.Storage.Streams.IRandomAccessStream])
  $decoder = Await ([Windows.Graphics.Imaging.BitmapDecoder]::CreateAsync($stream)) ([Windows.Graphics.Imaging.BitmapDecoder])
  $bitmap = Await ($decoder.GetSoftwareBitmapAsync()) ([Windows.Graphics.Imaging.SoftwareBitmap])
  $max = [Windows.Media.Ocr.OcrEngine]::MaxImageDimension
  if ($bitmap.PixelWidth -gt $max -or $bitmap.PixelHeight -gt $max) { $stream.Dispose(); '{""error"":""too-big"",""max"":' + $max + '}'; exit 0 }
  $result = Await ($engine.RecognizeAsync($bitmap)) ([Windows.Media.Ocr.OcrResult])
  $lines = New-Object System.Collections.ArrayList
  foreach ($line in $result.Lines) {
    $x1 = [double]::MaxValue; $y1 = [double]::MaxValue; $x2 = 0.0; $y2 = 0.0
    foreach ($w in $line.Words) {
      $r = $w.BoundingRect
      if ($r.X -lt $x1) { $x1 = $r.X }
      if ($r.Y -lt $y1) { $y1 = $r.Y }
      if ($r.X + $r.Width -gt $x2) { $x2 = $r.X + $r.Width }
      if ($r.Y + $r.Height -gt $y2) { $y2 = $r.Y + $r.Height }
    }
    $null = $lines.Add([ordered]@{ t = $line.Text; x = $x1; y = $y1; w = $x2 - $x1; h = $y2 - $y1 })
  }
  $stream.Dispose()
  [ordered]@{ lang = $engine.RecognizerLanguage.LanguageTag; lines = $lines.ToArray() } | ConvertTo-Json -Depth 4 -Compress
} catch {
  [ordered]@{ error = $_.Exception.Message } | ConvertTo-Json -Compress
}
";

        /// <summary>
        /// Recognizes the top part of <paramref name="image"/> (where a mail's subject, sender and date are). Small text is
        /// enlarged first because the engine reads larger glyphs much better. Throws <see cref="OcrUnavailableException"/>.
        /// </summary>
        public static async Task<(List<OcrLine> Lines, string Language)> RecognizeTopAsync(BitmapSource image, int maxHeight = 1100)
        {
            // Pass 1 finds how tall the text is; pass 2 (when needed) re-reads at the scale that makes the text TargetTextHeight
            // tall. Before, the scale came from the capture's width (≤ 4000 px), so the same mail was read at a different text
            // size every time depending on how wide the area was dragged.
            double s1 = AutoScale(image, maxHeight, 4000);
            var first = await RecognizeAtAsync(image, maxHeight, s1);
            double textH = TypicalHeight(first.Lines);
            if (textH <= 0) return first;
            double s2 = Math.Clamp(s1 * TargetTextHeight / textH, 1.0, 4.0);
            if (Math.Abs(s2 / s1 - 1) < 0.12) return first;
            try { return await RecognizeAtAsync(image, maxHeight, s2); }
            catch (OcrUnavailableException) { return first; }
        }

        /// <summary>
        /// Text height (OCR line box, in the enlarged image) the engine reads best at — from the test captures of the company web
        /// mail, the run whose label lines came out ~35 px tall read names and addresses best.
        /// </summary>
        private const double TargetTextHeight = 36;

        private static double AutoScale(BitmapSource image, int maxHeight, int maxSide)
        {
            int w = image.PixelWidth, h = Math.Min(image.PixelHeight, maxHeight);
            return Math.Max(1.0, Math.Min(3.0, Math.Min((double)maxSide / w, (double)maxSide / h)));
        }

        /// <summary>Median height of the ordinary text lines (ignores one-character bits and big logo/signature lines).</summary>
        private static double TypicalHeight(List<OcrLine> lines)
        {
            var hs = lines.Where(l => l.Text.Trim().Length >= 2 && l.H > 0).Select(l => l.H).OrderBy(x => x).ToList();
            if (hs.Count < 3) return 0;
            return hs[hs.Count / 2];
        }

        /// <summary>One read at <paramref name="scale"/>; if the engine says the image is too big, at the largest scale it takes.</summary>
        private static async Task<(List<OcrLine> Lines, string Language)> RecognizeAtAsync(BitmapSource image, int maxHeight, double scale)
        {
            try { return await RecognizeOnceAsync(Prepare(image, maxHeight, scale)); }
            catch (TooBigException big)
            {
                int w = image.PixelWidth, h = Math.Min(image.PixelHeight, maxHeight);
                return await RecognizeOnceAsync(Prepare(image, maxHeight, Math.Min(scale, Math.Min((double)big.Max / w, (double)big.Max / h))));
            }
        }

        private sealed class TooBigException : Exception
        {
            public TooBigException(int max) { Max = max; }
            public int Max { get; }
        }

        private static async Task<(List<OcrLine> Lines, string Language)> RecognizeOnceAsync(BitmapSource prepared)
        {
            string dir = Path.Combine(Path.GetTempPath(), "ProjectManagementBoard");
            Directory.CreateDirectory(dir);
            string png = Path.Combine(dir, $"ocr_{Guid.NewGuid():N}.png");
            string ps1 = Path.Combine(dir, "mail_ocr.ps1");
            try
            {
                await Task.Run(() =>
                {
                    var enc = new PngBitmapEncoder();
                    enc.Frames.Add(BitmapFrame.Create(prepared));
                    using (var fs = File.Create(png)) enc.Save(fs);
                    File.WriteAllText(ps1, Script, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));   // BOM: PS 5.1 reads it as UTF-8
                });

                string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                if (!File.Exists(exe)) throw new OcrUnavailableException("Windows PowerShell을 찾을 수 없어요.");
                var psi = new ProcessStartInfo(exe)
                {
                    UseShellExecute = false, CreateNoWindow = true,
                    RedirectStandardOutput = true, RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
                };
                foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", ps1, "-ImagePath", png, "-Lang", "ko" })
                    psi.ArgumentList.Add(a);

                using var proc = Process.Start(psi) ?? throw new OcrUnavailableException("PowerShell을 실행하지 못했어요.");
                var stdout = proc.StandardOutput.ReadToEndAsync();
                var stderr = proc.StandardError.ReadToEndAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                try { await proc.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
                    throw new OcrUnavailableException("글자 인식이 너무 오래 걸려서 멈췄어요.");
                }
                string output = (await stdout).Trim();
                string error = (await stderr).Trim();
                int start = output.IndexOf('{');
                if (start < 0)
                    throw new OcrUnavailableException(error.Length > 0 ? $"글자 인식을 실행하지 못했어요: {FirstLine(error)}" : "글자 인식 결과가 비어 있어요.");
                return Parse(output[start..]);
            }
            finally
            {
                try { File.Delete(png); } catch { /* temp file */ }
            }
        }

        private static (List<OcrLine>, string) Parse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("error", out var err))
            {
                string e = err.GetString() ?? "";
                if (e == "too-big" && root.TryGetProperty("max", out var mx) && mx.TryGetInt32(out int max) && max > 500)
                    throw new TooBigException(max - 8);
                throw new OcrUnavailableException(e == "no-engine"
                    ? "이 PC에 Windows 글자 인식(OCR) 언어가 없어요. 설정 → 시간 및 언어 → 언어에서 한국어의 '광학 문자 인식'을 설치해 주세요."
                    : $"글자 인식 중 오류: {e}");
            }
            var lines = new List<OcrLine>();
            if (root.TryGetProperty("lines", out var arr))
            {
                IEnumerable<JsonElement> items = arr.ValueKind == JsonValueKind.Array ? arr.EnumerateArray() : new[] { arr };   // PS 5.1 may unwrap a single item
                foreach (var l in items)
                {
                    if (l.ValueKind != JsonValueKind.Object) continue;
                    string t = l.TryGetProperty("t", out var tv) ? tv.GetString() ?? "" : "";
                    double Num(string k) => l.TryGetProperty(k, out var v) && v.TryGetDouble(out var d) ? d : 0;
                    if (t.Trim().Length > 0) lines.Add(new OcrLine(t.Trim(), Num("x"), Num("y"), Num("w"), Num("h")));
                }
            }
            string lang = root.TryGetProperty("lang", out var lv) ? lv.GetString() ?? "" : "";
            return (lines, lang);
        }

        /// <summary>
        /// Top part only, enlarged up to ×3 with high-quality filtering: web mail headers use ~12 px text, which the engine
        /// misreads (보낸사람 → 선낸사람, 9 → 3) unless the glyphs are made much bigger. Must run on the UI thread.
        /// </summary>
        private static BitmapSource Prepare(BitmapSource image, int maxHeight, double scale)
        {
            int w = image.PixelWidth, h = Math.Min(image.PixelHeight, maxHeight);
            BitmapSource src = image;
            if (h < image.PixelHeight)
            {
                var crop = new CroppedBitmap(image, new Int32Rect(0, 0, w, h));
                crop.Freeze();
                src = crop;
            }
            if (scale <= 1.05) return src;
            int pw = (int)(w * scale), ph = (int)(h * scale);
            var visual = new DrawingVisual();
            RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
            using (var dc = visual.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, pw, ph));
                dc.DrawImage(src, new Rect(0, 0, pw, ph));
            }
            var big = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
            big.Render(visual);
            big.Freeze();
            return big;
        }

        private static string FirstLine(string s)
        {
            int i = s.IndexOfAny(new[] { '\r', '\n' });
            return i < 0 ? s : s[..i];
        }
    }
}
