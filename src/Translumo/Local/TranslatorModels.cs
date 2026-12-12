using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
namespace Translumo.Local;

internal enum TranslatorFit { Fits, Slower, MostlyCpu, CpuOnly }

/// <summary>How a translator model of a given size is expected to run on this PC.</summary>
internal sealed record TranslatorEstimate(TranslatorFit Fit, int GpuLayers, int SecondsPerPage, bool Recommended, string Words);

internal sealed record TranslatorModel(string Folder, string Name, long Bytes, int Layers);

internal sealed record RemoteModelFile(string Repository, string Path, long Bytes, string Sha256);

internal static class TranslatorModels
{
    // Measured 2026-12-06 on a 6 GB card, 13 screens of one chapter, Best quality:
    // Hy-MT2-1.8B (1820 MiB file) holds 2227 MiB and takes 10.5 s a screen, 2.1 s of it translation;
    // Hy-MT2-7B Q4_K_M (4410 MiB file) fits beside nothing else: 26.0 s a screen, translation three times its own speed.
    internal const int WorkingMiB = 500;      // four translation slots and work buffers, both models
    internal const int PageReaderMiB = 1250;  // detector, recognizer and cleaner together
    internal const int OtherAppsMiB = 1500;   // browser and desktop; 1.4 to 2.1 GB were seen
    internal const int ReserveMiB = 250;      // Windows never hands out the last part of the card
    private const double RestOfPageSeconds = 8.4, TranslateSecondsPerMiB = 2.1 / 1820;
    // shortcut: one allowance for other apps instead of probing live use, which would count our own models; probe when a reader reports a wrong verdict.

    internal static TranslatorEstimate Estimate(long fileBytes, int layers, long? totalMiB)
    {
        double file = fileBytes / 1048576.0, translate = file * TranslateSecondsPerMiB;
        int Page(double factor) => (int)Math.Round(RestOfPageSeconds + translate * factor);
        if (totalMiB is not { } total)
            return new(TranslatorFit.CpuOnly, 0, Page(10), false, "No NVIDIA graphics card found. It would run on the processor only, very slowly.");
        double need = file + WorkingMiB, card = total - ReserveMiB;
        if (need + PageReaderMiB + OtherAppsMiB <= card)
            return new(TranslatorFit.Fits, 99, Page(1), true, $"Fits this PC. About {Page(1)}\u00A0s a page.");
        if (need <= card)
            return new(TranslatorFit.Slower, 99, Page(3), false,
                $"Runs, but it shares the graphics card with the page reader. About {Page(3)}\u00A0s a page, and it uses most of the free memory.");
        // Too large for the card: keep what fits on it and run the rest on the processor. Each layer moved costs speed.
        int count = Math.Max(1, layers), kept = (int)Math.Clamp(Math.Floor((card - WorkingMiB) * count / file), 0, count);
        double slowdown = 1 + 9 * (1 - kept / (double)count);
        return new(TranslatorFit.MostlyCpu, kept, Page(3 * slowdown), false,
            $"Too large for this graphics card. {count - kept} of {count} layers would run on the processor: about {Page(3 * slowdown)}\u00A0s a page and {Math.Ceiling(file * (count - kept) / count / 1024)}\u00A0GB of memory.");
    }

    /// <summary>The model's layer count from its GGUF header, or 0 when the file is not a readable GGUF.</summary>
    internal static int ReadLayers(string path)
    {
        try
        {
            using var reader = new BinaryReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16), Encoding.UTF8);
            if (reader.ReadUInt32() != 0x46554747 || reader.ReadUInt32() < 2) return 0; // "GGUF", version 2 or later
            reader.ReadUInt64();
            ulong pairs = reader.ReadUInt64();
            for (ulong index = 0; index < pairs && index < 4096; index++)
            {
                string key = Text(reader);
                uint type = reader.ReadUInt32();
                if (key.EndsWith(".block_count", StringComparison.Ordinal) && type is 4 or 5 or 10 or 11)
                    return (int)Math.Min(4096, type is 4 or 5 ? reader.ReadUInt32() : reader.ReadUInt64());
                Skip(reader, type);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        return 0;

        static string Text(BinaryReader reader)
        {
            ulong length = reader.ReadUInt64();
            if (length > 1 << 20) throw new InvalidDataException("GGUF key is too long.");
            return Encoding.UTF8.GetString(reader.ReadBytes((int)length));
        }
        static void Skip(BinaryReader reader, uint type)
        {
            long Size(uint kind) => kind switch { 0 or 1 or 7 => 1, 2 or 3 => 2, 4 or 5 or 6 => 4, 10 or 11 or 12 => 8, _ => throw new InvalidDataException("Unknown GGUF value type.") };
            if (type == 8) { reader.BaseStream.Seek(checked((long)reader.ReadUInt64()), SeekOrigin.Current); return; }
            if (type != 9) { reader.BaseStream.Seek(Size(type), SeekOrigin.Current); return; }
            uint element = reader.ReadUInt32();
            ulong count = reader.ReadUInt64();
            if (element == 9) throw new InvalidDataException("Nested GGUF arrays are not expected in a header.");
            if (element != 8) { reader.BaseStream.Seek(checked(Size(element) * (long)count), SeekOrigin.Current); return; }
            for (ulong index = 0; index < count; index++) reader.BaseStream.Seek(checked((long)reader.ReadUInt64()), SeekOrigin.Current);
        }
    }

    /// <summary>Every folder under models/ that holds exactly one GGUF file, the shape the translator worker accepts.</summary>
    internal static IReadOnlyList<TranslatorModel> Installed(string root)
    {
        string models = Path.Combine(root, "models");
        if (!Directory.Exists(models)) return Array.Empty<TranslatorModel>();
        return Directory.EnumerateDirectories(models)
            .Select(folder => (folder, files: Directory.GetFiles(folder, "*.gguf")))
            .Where(item => item.files.Length == 1)
            .Select(item => new TranslatorModel(item.folder, Path.GetFileNameWithoutExtension(item.files[0]), new FileInfo(item.files[0]).Length, ReadLayers(item.files[0])))
            .OrderBy(model => model.Bytes).ToArray();
    }

    /// <summary>A Hugging Face repository, and the file when the link names one, from a pasted link or "owner/name".</summary>
    internal static (string Repository, string? File)? ParseSource(string text)
    {
        var match = Regex.Match(text.Trim(), @"^(?:https?://(?:www\.)?huggingface\.co/|hf\.co/)?(?<repo>[\w.-]+/[\w.-]+?)(?:/(?:blob|resolve)/[^/]+/(?<file>[^?#]+\.gguf))?(?:/tree/[^?#]*)?/?(?:[?#].*)?$", RegexOptions.IgnoreCase);
        if (!match.Success) return null;
        return (match.Groups["repo"].Value, match.Groups["file"].Success ? Uri.UnescapeDataString(match.Groups["file"].Value) : null);
    }

    private static readonly HttpClient Web = new() { Timeout = Timeout.InfiniteTimeSpan, DefaultRequestHeaders = { { "User-Agent", "gguf-installer" } } };

    internal static async Task<IReadOnlyList<RemoteModelFile>> ListAsync(string repository, CancellationToken token)
    {
        using var reply = await Web.GetAsync($"https://huggingface.co/api/models/{repository}/tree/main", token);
        if (!reply.IsSuccessStatusCode) throw new InvalidOperationException($"Hugging Face has no public model at {repository}.");
        using var document = JsonDocument.Parse(await reply.Content.ReadAsStringAsync(token));
        var files = new List<RemoteModelFile>();
        foreach (var item in document.RootElement.EnumerateArray())
        {
            string path = item.GetProperty("path").GetString() ?? "";
            if (!path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || !item.TryGetProperty("lfs", out var lfs)) continue;
            files.Add(new(repository, path, item.GetProperty("size").GetInt64(), lfs.GetProperty("oid").GetString() ?? ""));
        }
        return files.OrderBy(file => file.Bytes).ToArray();
    }

    private static string FolderFor(string root, string fileName)
    {
        string name = Regex.Replace(Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant(), @"[^a-z0-9._-]+", "-").Trim('-', '.');
        if (name.Length == 0) throw new InvalidOperationException("The model file needs a name.");
        string folder = Path.Combine(root, "models", name);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any(entry => !entry.EndsWith(".part", StringComparison.Ordinal)))
            throw new InvalidOperationException($"A model named {name} is already installed.");
        Directory.CreateDirectory(folder);
        return folder;
    }

    private static void RequireSpace(string folder, long bytes)
    {
        long free = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
        if (free < bytes + (1L << 30))
            throw new InvalidOperationException($"Not enough disk space: the model needs {bytes / 1073741824.0:0.0} GB and the drive has {free / 1073741824.0:0.0} GB free.");
    }

    /// <summary>Downloads one GGUF into its own folder under models/ and checks it against the publisher's SHA-256.</summary>
    internal static async Task<string> DownloadAsync(string root, RemoteModelFile file, IProgress<double> progress, CancellationToken token)
    {
        string folder = FolderFor(root, Path.GetFileName(file.Path)), target = Path.Combine(folder, Path.GetFileName(file.Path)), part = target + ".part";
        try
        {
            RequireSpace(folder, file.Bytes);
            using var reply = await Web.GetAsync($"https://huggingface.co/{file.Repository}/resolve/main/{Uri.EscapeDataString(file.Path).Replace("%2F", "/")}", HttpCompletionOption.ResponseHeadersRead, token);
            reply.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var source = await reply.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true))
            {
                var buffer = new byte[1 << 20];
                long done = 0;
                for (int read; (read = await source.ReadAsync(buffer, token)) > 0;)
                {
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    hash.AppendData(buffer, 0, read);
                    progress.Report((done += read) / (double)Math.Max(1, file.Bytes));
                }
            }
            if (!Convert.ToHexString(hash.GetHashAndReset()).Equals(file.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The download does not match the publisher's checksum. Nothing was installed.");
            File.Move(part, target);
            File.WriteAllText(Path.Combine(folder, "provisioned.json"), JsonSerializer.Serialize(new { model = file.Repository, file = file.Path, sha256 = file.Sha256 }));
            return folder;
        }
        catch
        {
            // A half-written model folder would be listed as broken, so a failed install leaves nothing behind.
            try { Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Copies a GGUF from disk into its own folder under models/.</summary>
    internal static async Task<string> ImportAsync(string root, string path, CancellationToken token)
    {
        if (ReadLayers(path) == 0) throw new InvalidOperationException("That file is not a GGUF model this app can read.");
        string folder = FolderFor(root, Path.GetFileName(path)), target = Path.Combine(folder, Path.GetFileName(path));
        try
        {
            RequireSpace(folder, new FileInfo(path).Length);
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
            await using var output = new FileStream(target + ".part", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20, true);
            await source.CopyToAsync(output, token);
        }
        catch
        {
            try { Directory.Delete(folder, true); } catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            throw;
        }
        File.Move(target + ".part", target);
        return folder;
    }
}
