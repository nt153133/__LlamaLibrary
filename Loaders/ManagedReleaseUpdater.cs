using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Formats.Tar;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LlamaLibrary.Loaders.Hashing;
using SevenZip;

namespace LlamaLibrary.Loaders;

internal sealed class ManagedReleaseUpdater(HttpClient http, string folder, string assemblyName)
{
    private const string InstalledMarker = ".ll-updater-release";
    private const long PackageLimit = 512L * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
    private string Work => WorkDirectory(target);
    private string Backup => Path.Combine(Work, "backup");

    internal Action<string>? ReportInstalled { get; init; }

    // RebornBuddy's recursive source compiler skips obj directories.
    private static string WorkDirectory(string full) =>
        Path.Combine(Path.GetDirectoryName(full)!, "obj", "LlamaLibrary.Updater", Path.GetFileName(full));

    internal static FileStream Lock(string folder)
    {
        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        string work = WorkDirectory(full);
        Directory.CreateDirectory(work);
        return new FileStream(Path.Combine(work, "update.lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    internal void Recover()
    {
        if (Directory.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The update target is a reparse point.");
        if (Directory.Exists(Backup) && !Directory.Exists(target))
            Directory.Move(Backup, target);
        else if (Directory.Exists(Backup))
            TryDelete(Backup);
        foreach (string staging in Directory.EnumerateDirectories(Work, "stage-*"))
            TryDelete(staging);
        foreach (string file in Directory.EnumerateFiles(Work, "stage-*"))
            File.Delete(file);
    }

    internal async Task<bool?> Update(string checkPrefix, string identityQuery, Func<Version?> localVersion)
    {
        var checkOrigin = new Uri(checkPrefix);
        if (checkOrigin.Scheme != "https" ||
            checkOrigin.Host is not ("updates.ffxivbots.com" or "updates-cn.ffxivbots.com"))
            return null;

        bool fresh = !File.Exists(Path.Combine(target, assemblyName));
        string installed = fresh ? string.Empty : ReadInstalled();
        var local = fresh ? null : localVersion();
        string version = fresh ? "0.0" : local is null || local.ToString().Trim('0', '.').Length == 0
            ? "0.0.0.1" : local.ToString();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            string? staging = null;
            try
            {
                using var response = await Check(checkPrefix, identityQuery, version, installed).ConfigureAwait(false);
                RetryIfNeeded(response);
                if (!response.Headers.TryGetValues("X-Updater-Protocol", out var protocols) || !protocols.Contains("1"))
                {
                    if (response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.NotFound)
                        return null;
                    response.EnsureSuccessStatusCode();
                }
                if (response.StatusCode == HttpStatusCode.NoContent) return true;
                if ((int)response.StatusCode != 226) throw new InvalidDataException("Unexpected managed updater response.");
                if (response.Content.Headers.ContentLength > 4 * 1024 * 1024)
                    throw new InvalidDataException("Updater manifest is too large.");
                using var manifest = new MemoryStream();
                await CopyBounded(response, manifest, 4 * 1024 * 1024).ConfigureAwait(false);
                var release = JsonSerializer.Deserialize<Release>(manifest.ToArray(), Json);
                if (release == null || !IsHex(release.ReleaseId, 64) || !Version.TryParse(release.Version, out _))
                    throw new InvalidDataException("Invalid updater release identity.");

                staging = Path.Combine(Work, "stage-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                if (fresh && release.Archive != null)
                    await StageArchive(release.Archive, staging, checkOrigin, release.ReleaseId).ConfigureAwait(false);
                else if (!fresh && release.Files != null)
                    await StageFiles(release.Files, staging, checkOrigin, release.ReleaseId).ConfigureAwait(false);
                else
                    throw new InvalidDataException("Updater response does not match the install state.");

                if (!File.Exists(Path.Combine(staging, assemblyName)))
                    throw new InvalidDataException("Update package has no main assembly.");
                using var confirmed = await Check(checkPrefix, identityQuery, release.Version, release.ReleaseId).ConfigureAwait(false);
                RetryIfNeeded(confirmed);
                if (confirmed.StatusCode != HttpStatusCode.NoContent)
                    throw new RetryRelease(TimeSpan.Zero);
                File.WriteAllText(Path.Combine(staging, InstalledMarker), release.ReleaseId);
                Install(staging);
                ReportInstalled?.Invoke(fresh
                    ? $"Installed version {release.Version} (managed release {release.ReleaseId[..12]})."
                    : $"Updated from {local?.ToString() ?? "an unknown version"} to {release.Version} (managed release {release.ReleaseId[..12]}).");
                return true;
            }
            catch (RetryRelease retry)
            {
                if (attempt == 2) throw new IOException("Managed release changed or is temporarily unavailable.", retry);
                await Task.Delay(retry.Delay).ConfigureAwait(false);
            }
            finally
            {
                if (staging != null) TryDelete(staging);
            }
        }
        throw new InvalidOperationException("Unreachable updater retry state.");
    }

    private string ReadInstalled()
    {
        string path = Path.Combine(target, InstalledMarker);
        if (!File.Exists(path) || new FileInfo(path).Length != 64) return string.Empty;
        string value = File.ReadAllText(path);
        return IsHex(value, 64) ? value : string.Empty;
    }

    private Task<HttpResponseMessage> Check(string prefix, string identity, string version, string id) =>
        http.GetAsync(prefix + Uri.EscapeDataString(version) + identity + "&updater=1&releaseId=" + id,
            HttpCompletionOption.ResponseHeadersRead);

    private static void RetryIfNeeded(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.Gone) throw new RetryRelease(TimeSpan.Zero);
        if (response.StatusCode == HttpStatusCode.ServiceUnavailable ||
            response.StatusCode == HttpStatusCode.NotFound && response.Headers.RetryAfter is not null)
        {
            var delay = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
            throw new RetryRelease(TimeSpan.FromSeconds(Math.Clamp(delay.TotalSeconds, 0, 5)));
        }
    }

    private async Task StageFiles(ReleaseFile[] files, string staging, Uri origin, string id)
    {
        if (files.Length is 0 or > 4096) throw new InvalidDataException("Invalid release file count.");
        ValidatePaths(files.Select(file => file.Path));
        long total = 0;
        foreach (var file in files)
        {
            if (file.Length < 0 || file.Length > PackageLimit || (total += file.Length) > PackageLimit
                || !IsHex(file.Xxh128, 32) || !IsHex(file.Sha256, 64))
                throw new InvalidDataException("Invalid release file metadata.");
            string output = Path.Combine(staging, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            if (TryCopyLocal(file, output)) continue;

            string temporary = output + "." + Guid.NewGuid().ToString("N");
            try
            {
                using var frame = await Download(file.Url, origin, id, file.CompressedSize, temporary).ConfigureAwait(false);
                using var decoded = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite);
                Decode(frame, decoded, file.Length, 1 << 21);
                VerifySha(decoded, file.Sha256);
            }
            finally { File.Delete(temporary); }
        }
    }

    private bool TryCopyLocal(ReleaseFile file, string output)
    {
        string source = target;
        try
        {
            foreach (var part in file.Path.Split('/'))
            {
                source = Path.Combine(source, part);
                if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) return false;
            }
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length != file.Length) return false;
            var hash = new XxHash128();
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                int count;
                while ((count = input.Read(buffer)) != 0) hash.Append(buffer.AsSpan(0, count));
                if (Convert.ToHexStringLower(hash.GetCurrentHash()) != file.Xxh128) return false;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
            input.Position = 0;
            using var copy = File.Open(output, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            input.CopyTo(copy);
            return true;
        }
        catch (IOException)
        {
            File.Delete(output);
            return false;
        }
    }

    private async Task StageArchive(ReleaseArchive archive, string staging, Uri origin, string id)
    {
        if (archive.TarSize < 0 || archive.TarSize > PackageLimit + 8 * 1024 * 1024 || !IsHex(archive.Sha256, 64))
            throw new InvalidDataException("Invalid full archive metadata.");
        string framePath = staging + ".frame";
        string tarPath = staging + ".tar";
        try
        {
            using var frame = await Download(archive.Url, origin, id, archive.Size, framePath).ConfigureAwait(false);
            VerifySha(frame, archive.Sha256);
            using var tar = new FileStream(tarPath, FileMode.CreateNew, FileAccess.ReadWrite);
            Decode(frame, tar, archive.TarSize, 1 << 22);
            tar.Position = 0;
            using (var reader = new TarReader(tar, leaveOpen: true))
            {
                List<string> paths = [];
                while (reader.GetNextEntry() is { } entry)
                {
                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)
                        || paths.Count == 4096) throw new InvalidDataException("Invalid full archive entry.");
                    paths.Add(entry.Name);
                }
                ValidatePaths(paths);
            }
            tar.Position = 0;
            await TarFile.ExtractToDirectoryAsync(tar, staging, overwriteFiles: false).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(framePath);
            File.Delete(tarPath);
        }
    }

    private async Task<FileStream> Download(string url, Uri origin, string id, long size, string temporary)
    {
        if (size < 21 || size > PackageLimit + 8 * 1024 * 1024 || !Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || uri.GetLeftPart(UriPartial.Authority) != origin.GetLeftPart(UriPartial.Authority)
            || !uri.AbsolutePath.StartsWith("/updater/v1/", StringComparison.Ordinal)
            || !uri.AbsolutePath.Contains("/releases/" + id + "/", StringComparison.Ordinal)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidDataException("Invalid managed download location or size.");

        using var reply = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
        RetryIfNeeded(reply);
        reply.EnsureSuccessStatusCode();
        var frame = new FileStream(temporary, FileMode.CreateNew, FileAccess.ReadWrite);
        try
        {
            await CopyBounded(reply, frame, size).ConfigureAwait(false);
            if (frame.Length != size) throw new InvalidDataException("Compressed size mismatch.");
            frame.Position = 0;
            return frame;
        }
        catch { frame.Dispose(); throw; }
    }

    private static async Task CopyBounded(HttpResponseMessage reply, Stream destination, long limit)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var input = await reply.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int read;
            while ((read = await input.ReadAsync(buffer.AsMemory(), timeout.Token).ConfigureAwait(false)) != 0)
            {
                if (destination.Length + read > limit) throw new InvalidDataException("Download exceeds declared limit.");
                await destination.WriteAsync(buffer.AsMemory(0, read), timeout.Token).ConfigureAwait(false);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static void Decode(Stream source, Stream destination, long length, int dictionary)
    {
        Span<byte> header = stackalloc byte[21];
        source.ReadExactly(header);
        if (header[0] != 93 || BinaryPrimitives.ReadInt32LittleEndian(header[1..]) != dictionary
            || BinaryPrimitives.ReadInt64LittleEndian(header[5..]) != length
            || BinaryPrimitives.ReadInt64LittleEndian(header[13..]) != source.Length - header.Length)
            throw new InvalidDataException("Invalid LlamaLibrary LZMA framing.");
        source.Position = 0;
        Helper.Decompress(source, destination);
        if (destination.Length != length) throw new InvalidDataException("Decompressed size mismatch.");
    }

    private static void VerifySha(Stream stream, string expected)
    {
        stream.Position = 0;
        if (Convert.ToHexStringLower(SHA256.HashData(stream)) != expected)
            throw new InvalidDataException("SHA-256 mismatch in managed update.");
        stream.Position = 0;
    }

    private void Install(string staging)
    {
        bool existing = Directory.Exists(target);
        if (existing) Directory.Move(target, Backup);
        try { Directory.Move(staging, target); }
        catch
        {
            if (existing) Directory.Move(Backup, target);
            throw;
        }
        TryDelete(Backup);
    }

    private static void TryDelete(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void ValidatePaths(IEnumerable<string> names)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string name in names)
        {
            if (string.IsNullOrEmpty(name) || name.Length > 512 ||
                name.Split('/')[0].Equals(InstalledMarker, StringComparison.OrdinalIgnoreCase) || !paths.Add(name))
                throw new InvalidDataException("Invalid or duplicate update file path.");
            foreach (string component in name.Split('/'))
                if (component.Length is 0 or > 255 || component.EndsWith('.') || component.EndsWith(' ')
                    || component.Any(c => char.IsControl(c) || "<>:\"\\|?*".Contains(c))
                    || Regex.IsMatch(component.Split('.')[0].TrimEnd(), @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                    throw new InvalidDataException("Unsafe update file path.");
        }
        foreach (string path in paths)
            for (int slash = path.IndexOf('/'); slash >= 0; slash = path.IndexOf('/', slash + 1))
                if (paths.Contains(path[..slash])) throw new InvalidDataException("File and directory paths conflict.");
    }

    private static bool IsHex(string? value, int length) =>
        value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private sealed record Release(string ReleaseId, string Version, ReleaseArchive? Archive, ReleaseFile[]? Files);
    private sealed record ReleaseArchive(long Size, string Sha256, long TarSize, string Url);
    private sealed record ReleaseFile(string Path, long Length, string Xxh128, string Sha256, long CompressedSize, string Url);
    private sealed class RetryRelease(TimeSpan delay) : IOException
    {
        internal TimeSpan Delay { get; } = delay;
    }
}
