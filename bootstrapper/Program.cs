using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        ServicePointManager.DefaultConnectionLimit = 32;
        ServicePointManager.Expect100Continue = false;
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new BootstrapForm());
    }
}

internal sealed class BootstrapForm : Form
{
    private const string Tag = "v0.1.0-build.9.1";
    private const string BaseUrl = "https://github.com/gshellmr-code/android17-qemu-windows/releases/download/" + Tag + "/";
    private const string InstallerName = "Android17-QEMU-Setup.exe";
    private const int ChunkSize = 16 * 1024 * 1024;
    private const int MaxParallelChunks = 16;
    private readonly string[] Parts = {
        "Android17-QEMU-Setup.exe.part001",
        "Android17-QEMU-Setup.exe.part002"
    };
    private readonly Label status = new Label();
    private readonly ProgressBar progress = new ProgressBar();
    private readonly Button install = new Button();
    private readonly Label detail = new Label();
    private long downloadedBytes;
    private long totalBytes;

    public BootstrapForm()
    {
        Text = "Android 17 QEMU — Web Installer";
        ClientSize = new Size(560, 190);
        MinimumSize = new Size(576, 229);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        Font = new Font("Segoe UI", 9F);

        var heading = new Label {
            Text = "Android 17 QEMU",
            Font = new Font("Segoe UI", 16F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(24, 18)
        };
        status.AutoSize = false;
        status.Text = "Ready to download the installer";
        status.Location = new Point(26, 62);
        status.Size = new Size(505, 22);

        progress.Location = new Point(26, 92);
        progress.Size = new Size(505, 20);
        progress.Minimum = 0;
        progress.Maximum = 100;

        detail.Location = new Point(26, 119);
        detail.Size = new Size(505, 20);
        detail.Text = "Parallel, resumable downloads from the official GitHub Release.";

        install.Text = "Download and Install";
        install.Size = new Size(170, 34);
        install.Location = new Point(361, 145);
        install.Click += async (s, e) => await StartInstallAsync();

        Controls.Add(heading);
        Controls.Add(status);
        Controls.Add(progress);
        Controls.Add(detail);
        Controls.Add(install);
    }

    private async Task StartInstallAsync()
    {
        install.Enabled = false;
        string work = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Android17QEMU", "WebInstaller");
        string output = Path.Combine(work, InstallerName);

        try
        {
            Directory.CreateDirectory(work);
            DriveInfo drive = new DriveInfo(Path.GetPathRoot(work));
            if (drive.AvailableFreeSpace < 6L * 1024L * 1024L * 1024L)
                throw new InvalidOperationException("At least 6 GB of free disk space is required on the system drive.");

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var http = new HttpClient(handler))
            {
                http.Timeout = TimeSpan.FromHours(4);
                SetStatus("Reading release checksums...", 0, "Connecting to GitHub Releases");
                string manifest = await http.GetStringAsync(BaseUrl + "SHA256SUMS.txt");
                var hashes = ParseManifest(manifest);

                if (!hashes.ContainsKey(InstallerName))
                    throw new InvalidDataException("The release checksum manifest does not contain the installer hash.");

                var partInfos = await Task.WhenAll(Parts.Select(async part => {
                    if (!hashes.ContainsKey(part))
                        throw new InvalidDataException("Missing checksum for " + part);
                    long length = await GetRemoteLengthAsync(http, BaseUrl + part);
                    return new PartInfo { Name = part, Length = length };
                }));

                totalBytes = partInfos.Sum(p => p.Length);
                downloadedBytes = 0;
                foreach (var info in partInfos)
                {
                    string existingPart = Path.Combine(work, info.Name);
                    if (File.Exists(existingPart) && new FileInfo(existingPart).Length == info.Length &&
                        String.Equals(ComputeSha256(existingPart), hashes[info.Name], StringComparison.OrdinalIgnoreCase))
                    {
                        Interlocked.Add(ref downloadedBytes, info.Length);
                    }
                }

                // Both release parts are processed at the same time. Each part is split
                // into independently resumable HTTP byte-range chunks.
                var semaphore = new SemaphoreSlim(MaxParallelChunks);
                var partTasks = partInfos.Select(info => DownloadAndAssemblePartAsync(
                    http, info, work, hashes[info.Name], semaphore)).ToArray();
                await Task.WhenAll(partTasks);
                semaphore.Dispose();

                if (File.Exists(output)) File.Delete(output);
                SetStatus("Joining verified release parts...", 96, "Reconstructing " + InstallerName);
                using (var target = new FileStream(output, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
                {
                    foreach (var info in partInfos.OrderBy(p => Array.IndexOf(Parts, p.Name)))
                    {
                        string partPath = Path.Combine(work, info.Name);
                        using (var input = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                            await input.CopyToAsync(target, 1024 * 1024);
                    }
                    await target.FlushAsync();
                }

                SetStatus("Verifying complete installer...", 99, "Final SHA-256 integrity check");
                string finalHash = ComputeSha256(output);
                if (!String.Equals(finalHash, hashes[InstallerName], StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The reconstructed installer failed its final SHA-256 check. It will not be launched.");

                // Keep the verified part files until the final installer hash passes.
                foreach (var info in partInfos)
                    File.Delete(Path.Combine(work, info.Name));

                SetStatus("Verified. Starting installer...", 100, "Windows may ask for administrator permission.");
                var start = new ProcessStartInfo {
                    FileName = output,
                    WorkingDirectory = work,
                    UseShellExecute = true,
                    Verb = "runas"
                };
                Process.Start(start);
                MessageBox.Show(this,
                    "The installer was downloaded, verified, and started.\r\n\r\n" + output,
                    "Android 17 QEMU", MessageBoxButtons.OK, MessageBoxIcon.Information);
                Close();
            }
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            if (ex.NativeErrorCode == 1223)
                SetStatus("Administrator approval was cancelled.", 100, "The verified installer remains in the download folder.");
            else
                ShowError(ex.Message);
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
        }
        finally
        {
            if (!IsDisposed) install.Enabled = true;
        }
    }

    private async Task DownloadAndAssemblePartAsync(
        HttpClient http, PartInfo info, string work, string expectedHash, SemaphoreSlim semaphore)
    {
        string partPath = Path.Combine(work, info.Name);
        if (File.Exists(partPath) && new FileInfo(partPath).Length == info.Length &&
            String.Equals(ComputeSha256(partPath), expectedHash, StringComparison.OrdinalIgnoreCase))
        {
            SetProgressStatus("Part already verified: " + info.Name);
            return;
        }

        string chunkDirectory = Path.Combine(work, info.Name + ".chunks");
        Directory.CreateDirectory(chunkDirectory);
        int count = (int)((info.Length + ChunkSize - 1) / ChunkSize);
        var tasks = new List<Task>();
        for (int index = 0; index < count; index++)
        {
            int chunkIndex = index;
            long start = (long)chunkIndex * ChunkSize;
            long end = Math.Min(info.Length - 1, start + ChunkSize - 1);
            string chunkPath = Path.Combine(chunkDirectory, chunkIndex.ToString("D5") + ".chunk");
            tasks.Add(DownloadChunkWithLimitAsync(http, info, chunkIndex, start, end, chunkPath, semaphore));
        }
        await Task.WhenAll(tasks);

        SetStatus("Assembling " + info.Name + "...", CalculateProgress(), "Joining downloaded chunks in byte order.");
        string assembling = partPath + ".assembling";
        if (File.Exists(assembling)) File.Delete(assembling);
        using (var output = new FileStream(assembling, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true))
        {
            for (int index = 0; index < count; index++)
            {
                string chunkPath = Path.Combine(chunkDirectory, index.ToString("D5") + ".chunk");
                using (var input = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    await input.CopyToAsync(output, 1024 * 1024);
            }
            await output.FlushAsync();
        }

        if (new FileInfo(assembling).Length != info.Length)
            throw new InvalidDataException(info.Name + " has an unexpected assembled size.");
        string actualHash = ComputeSha256(assembling);
        if (!String.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(info.Name + " failed SHA-256 verification. Its resumable chunks have been retained for diagnosis/retry.");

        if (File.Exists(partPath)) File.Delete(partPath);
        File.Move(assembling, partPath);
        Directory.Delete(chunkDirectory, true);
        SetProgressStatus("Verified " + info.Name);
    }

    private async Task DownloadChunkWithLimitAsync(
        HttpClient http, PartInfo info, int index, long start, long end, string path, SemaphoreSlim semaphore)
    {
        await semaphore.WaitAsync();
        try
        {
            long expectedLength = end - start + 1;
            long existing = File.Exists(path) ? new FileInfo(path).Length : 0;
            if (existing > expectedLength)
            {
                File.Delete(path);
                existing = 0;
            }
            if (existing == expectedLength)
            {
                Interlocked.Add(ref downloadedBytes, existing);
                UpdateDownloadProgress(info.Name);
                return;
            }
            if (existing > 0)
            {
                Interlocked.Add(ref downloadedBytes, existing);
                UpdateDownloadProgress(info.Name);
            }

            long requestStart = start + existing;
            using (var request = new HttpRequestMessage(HttpMethod.Get, BaseUrl + info.Name))
            {
                request.Headers.Range = new RangeHeaderValue(requestStart, end);
                using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                {
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                        throw new InvalidDataException("The GitHub asset server did not honor HTTP Range requests for " + info.Name + ". Resume/parallel mode requires byte-range support.");
                    if (response.Content.Headers.ContentRange == null ||
                        response.Content.Headers.ContentRange.From != requestStart ||
                        response.Content.Headers.ContentRange.To != end)
                        throw new InvalidDataException("The server returned an unexpected byte range for " + info.Name + ".");

                    response.EnsureSuccessStatusCode();
                    using (var input = await response.Content.ReadAsStreamAsync())
                    using (var output = new FileStream(path, existing > 0 ? FileMode.Append : FileMode.Create,
                        FileAccess.Write, FileShare.None, 256 * 1024, true))
                    {
                        byte[] buffer = new byte[256 * 1024];
                        int read;
                        while ((read = await input.ReadAsync(buffer, 0, buffer.Length)) > 0)
                        {
                            await output.WriteAsync(buffer, 0, read);
                            Interlocked.Add(ref downloadedBytes, read);
                            UpdateDownloadProgress(info.Name);
                        }
                        await output.FlushAsync();
                    }
                }
            }

            if (!File.Exists(path) || new FileInfo(path).Length != expectedLength)
                throw new IOException("Chunk " + index + " of " + info.Name + " is incomplete. Run the installer again to resume it.");
        }
        finally
        {
            semaphore.Release();
        }
    }

    private static async Task<long> GetRemoteLengthAsync(HttpClient http, string url)
    {
        using (var request = new HttpRequestMessage(HttpMethod.Head, url))
        using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            response.EnsureSuccessStatusCode();
            if (!response.Content.Headers.ContentLength.HasValue || response.Content.Headers.ContentLength.Value <= 0)
                throw new InvalidDataException("Could not determine the release asset size. Parallel chunk download cannot continue.");
            return response.Content.Headers.ContentLength.Value;
        }
    }

    private void UpdateDownloadProgress(string partName)
    {
        long done = Interlocked.Read(ref downloadedBytes);
        int value = totalBytes > 0 ? (int)Math.Min(94, done * 94L / totalBytes) : 0;
        SetStatus("Downloading both parts in parallel...", value,
            FormatBytes(done) + " / " + FormatBytes(totalBytes) + " downloaded; interrupted chunks will resume next run.");
    }

    private void SetProgressStatus(string message)
    {
        SetStatus(message, CalculateProgress(), "Verified data is retained; incomplete chunks can be resumed.");
    }

    private int CalculateProgress()
    {
        return totalBytes > 0 ? (int)Math.Min(94, Interlocked.Read(ref downloadedBytes) * 94L / totalBytes) : 0;
    }

    private sealed class PartInfo
    {
        public string Name;
        public long Length;
    }

    private static Dictionary<string, string> ParseManifest(string text)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string[] fields = line.Trim().Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length >= 2 && fields[0].Length == 64)
                result[fields[1].TrimStart('*')] = fields[0];
        }
        return result;
    }

    private static string ComputeSha256(string path)
    {
        using (var sha = SHA256.Create())
        using (var stream = File.OpenRead(path))
            return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
    }

    private void SetStatus(string message, int value, string sub)
    {
        if (InvokeRequired)
        {
            BeginInvoke(new Action<string, int, string>(SetStatus), message, value, sub);
            return;
        }
        status.Text = message;
        progress.Value = Math.Max(progress.Minimum, Math.Min(progress.Maximum, value));
        detail.Text = sub;
    }

    private void ShowError(string message)
    {
        SetStatus("Installation preparation failed.", progress.Value, "Downloaded chunks are retained when safe to resume.");
        MessageBox.Show(this, message, "Android 17 QEMU — Error", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private static string FormatBytes(long bytes)
    {
        return (bytes / 1024d / 1024d).ToString("0.0") + " MB";
    }
}
