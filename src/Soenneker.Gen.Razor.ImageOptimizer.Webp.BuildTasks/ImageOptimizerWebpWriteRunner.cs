using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Gen.Razor.ImageOptimizer.Webp.BuildTasks.Abstract;
using Soenneker.Libvips.Util.Abstract;
using Soenneker.Libvips.Util.Options;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.File.Abstract;

namespace Soenneker.Gen.Razor.ImageOptimizer.Webp.BuildTasks;

public sealed class ImageOptimizerWebpWriteRunner : IImageOptimizerWebpWriteRunner
{
    private readonly ILibvipsUtil _libvipsUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IFileUtil _fileUtil;

    public ImageOptimizerWebpWriteRunner(ILibvipsUtil libvipsUtil, IDirectoryUtil directoryUtil, IFileUtil fileUtil)
    {
        _libvipsUtil = libvipsUtil ?? throw new ArgumentNullException(nameof(libvipsUtil));
        _directoryUtil = directoryUtil;
        _fileUtil = fileUtil;
    }

    public async ValueTask<int> Run(string[] args, CancellationToken cancellationToken)
    {
        Dictionary<string, string> map = ParseArgs(args);
        if (!TryGetRequiredPath(map, "--projectDir", null, out string? projectDirectory))
            return Fail("Missing required --projectDir");

        string wwwRoot = GetFullPath(GetOptional(map, "--wwwRoot") ?? "wwwroot", projectDirectory!);
        string? outputRoot = GetOptional(map, "--outputPath");
        if (outputRoot is not null)
            outputRoot = GetFullPath(outputRoot, projectDirectory!);

        string[]? sourceExtensions = null;
        if (GetOptional(map, "--sourceExtensions") is { } configured)
        {
            sourceExtensions = ParseList(configured);
            for (int i = 0; i < sourceExtensions.Length; i++)
                sourceExtensions[i] = sourceExtensions[i].TrimStart('.');
        }

        if (!TryParseInt(GetOptional(map, "--quality"), 80, 1, 100, out int quality))
            return Fail("WebP quality must be between 1 and 100");
        if (!TryParseInt(GetOptional(map, "--effort"), 4, 0, 6, out int effort))
            return Fail("WebP effort must be between 0 and 6");

        bool lossless = ParseBoolean(GetOptional(map, "--lossless"), false);
        bool stripMetadata = ParseBoolean(GetOptional(map, "--stripMetadata"), true);
        bool force = ParseBoolean(GetOptional(map, "--force"), false);
        bool failOnError = ParseBoolean(GetOptional(map, "--failOnError"), true);

        if (!await _directoryUtil.Exists(wwwRoot, cancellationToken))
        {
            Console.WriteLine($"Soenneker.Gen.Razor.ImageOptimizer.Webp: wwwroot not found; skipping '{wwwRoot}'.");
            return 0;
        }

        var options = new WebpOptions
        {
            Quality = quality,
            Effort = effort,
            Lossless = lossless,
            StripMetadata = stripMetadata
        };

        string settingsPath = GetFullPath(GetOptional(map, "--cachePath") ?? "obj/imageoptimizer-webp/settings.txt", projectDirectory!);
        string extensionSettings = sourceExtensions is null ? "png;jpg;jpeg" : string.Join(';', sourceExtensions);
        string settings = $"{quality}|{effort}|{lossless}|{stripMetadata}|{wwwRoot}|{outputRoot}|{extensionSettings}|{typeof(ImageOptimizerWebpWriteRunner).Assembly.ManifestModule.ModuleVersionId}";
        string? previousSettings = (await _fileUtil.Exists(settingsPath))
            ? await _fileUtil.Read(settingsPath, cancellationToken: cancellationToken)
            : null;
        int result = await Optimize(wwwRoot, outputRoot, sourceExtensions, options,
            force || !string.Equals(settings, previousSettings, StringComparison.Ordinal), failOnError, cancellationToken);
        if (result == 0 && failOnError && !string.Equals(settings, previousSettings, StringComparison.Ordinal))
        {
            await _directoryUtil.Create(Path.GetDirectoryName(settingsPath)!, cancellationToken: cancellationToken);
            await _fileUtil.WriteAtomically(settingsPath, settings, cancellationToken: cancellationToken);
        }
        return result;
    }

    private async ValueTask<int> Optimize(string wwwRoot, string? outputRoot, string[]? sourceExtensions,
        WebpOptions options, bool force, bool failOnError, CancellationToken cancellationToken)
    {
        string[] files = await _fileUtil.GetAllFileNamesInDirectoryRecursively(wwwRoot, log: false, cancellationToken);
        string[] sources = SelectSources(files, sourceExtensions);

        var generated = 0;
        var skipped = 0;
        var failed = 0;
        var claimedOutputs = new Dictionary<string, string>(sources.Length, StringComparer.OrdinalIgnoreCase);
        var sourcePaths = new HashSet<string>(sources, StringComparer.OrdinalIgnoreCase);

        foreach (string source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string output = GetOutputPath(source, wwwRoot, outputRoot);

            if (sourcePaths.Contains(output))
            {
                failed++;
                await Console.Error.WriteLineAsync(
                    $"Refusing to overwrite source image '{output}'. Remove 'webp' from ImageOptimizerWebpSourceExtensions.");
                if (failOnError)
                    return 1;
                continue;
            }

            if (!claimedOutputs.TryAdd(output, source))
            {
                failed++;
                await Console.Error.WriteLineAsync($"Output collision: '{source}' and '{claimedOutputs[output]}' both map to '{output}'.");
                if (failOnError)
                    return 1;
            }
        }

        // Reserve destinations before starting workers. Each worker launches a threaded encoder.
        await Parallel.ForEachAsync(claimedOutputs, new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 4),
            CancellationToken = cancellationToken
        }, async (pair, token) =>
        {
            if (failOnError && Volatile.Read(ref failed) != 0)
                return;
            (string output, string source) = pair;
            if (!force && await IsUpToDate(source, output, token))
            {
                Interlocked.Increment(ref skipped);
                return;
            }

            string outputDirectory = Path.GetDirectoryName(output)!;
            await _directoryUtil.Create(outputDirectory, log: false, token);
            string temporaryOutput = Path.Combine(outputDirectory, $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp.webp");

            try
            {
                await _libvipsUtil.ConvertToWebp(source, temporaryOutput, options, token);
                await _fileUtil.Move(temporaryOutput, output, log: false, token);
                Interlocked.Increment(ref generated);
                Console.WriteLine($"Optimized {Path.GetRelativePath(wwwRoot, source)} -> {output}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                Interlocked.Increment(ref failed);
                await Console.Error.WriteLineAsync($"Failed to optimize '{source}' as WebP: {exception.Message}");
            }
            finally
            {
                await _fileUtil.TryDelete(temporaryOutput, log: false, CancellationToken.None);
            }
        });

        Console.WriteLine(
            $"Soenneker.Gen.Razor.ImageOptimizer.Webp: {sources.Length} source(s), {generated} generated, {skipped} up-to-date, {failed} failed.");
        return failed > 0 && failOnError ? 1 : 0;
    }

    private async ValueTask<bool> IsUpToDate(string source, string output, CancellationToken cancellationToken)
    {
        DateTimeOffset? outputModified = await _fileUtil.GetLastModified(output, cancellationToken);
        if (outputModified is null)
            return false;

        DateTimeOffset? sourceModified = await _fileUtil.GetLastModified(source, cancellationToken);
        return sourceModified is not null && outputModified >= sourceModified;
    }

    private static string[] SelectSources(string[] files, string[]? sourceExtensions)
    {
        if (files.Length == 0 || sourceExtensions is { Length: 0 })
            return [];

        HashSet<string>.AlternateLookup<ReadOnlySpan<char>> lookup = default;
        if (sourceExtensions is not null)
        {
            var extensions = new HashSet<string>(sourceExtensions.Length, StringComparer.OrdinalIgnoreCase);
            foreach (string extension in sourceExtensions)
                extensions.Add("." + extension);
            lookup = extensions.GetAlternateLookup<ReadOnlySpan<char>>();
        }

        int[]? rented = null;
        Span<int> indices = files.Length <= 256 ? stackalloc int[files.Length] : (rented = ArrayPool<int>.Shared.Rent(files.Length));
        try
        {
            int count = 0;
            bool sorted = true;
            for (int i = 0; i < files.Length; i++)
            {
                ReadOnlySpan<char> extension = Path.GetExtension(files[i].AsSpan());
                if (sourceExtensions is null ? !IsDefaultExtension(extension) : !lookup.Contains(extension))
                    continue;

                if (sorted && count != 0 && StringComparer.OrdinalIgnoreCase.Compare(files[indices[count - 1]], files[i]) > 0)
                    sorted = false;
                indices[count++] = i;
            }

            if (count == 0)
                return [];
            if (sorted && count == files.Length)
                return files;
            if (!sorted)
                SortIndices(indices[..count], files);

            var sources = new string[count];
            for (int i = 0; i < count; i++)
                sources[i] = files[indices[i]];
            return sources;
        }
        finally
        {
            if (rented is not null)
                ArrayPool<int>.Shared.Return(rented);
        }
    }

    private static bool IsDefaultExtension(ReadOnlySpan<char> extension) =>
        extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
        extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase);

    private static void SortIndices(Span<int> indices, string[] files)
    {
        // Break case-insensitive ties by input position to preserve stable ordering.
        indices.Sort((left, right) =>
        {
            int order = StringComparer.OrdinalIgnoreCase.Compare(files[left], files[right]);
            return order != 0 ? order : left.CompareTo(right);
        });
    }

    private static string GetOutputPath(string source, string wwwRoot, string? outputRoot)
    {
        if (outputRoot is null)
            return Path.ChangeExtension(source, ".webp");

        return Path.Combine(outputRoot, Path.ChangeExtension(Path.GetRelativePath(wwwRoot, source), ".webp"));
    }

    private static bool TryGetRequiredPath(IReadOnlyDictionary<string, string> map, string key, string? basePath, out string? path)
    {
        path = GetOptional(map, key);
        if (path is null)
            return false;
        path = GetFullPath(path, basePath ?? Environment.CurrentDirectory);
        return true;
    }

    private static string GetFullPath(string path, string basePath)
    {
        path = path.Trim().Trim('"');
        return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(basePath, path));
    }

    private static string[] ParseList(string value) => value.Split([';', ','],
        StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool TryParseInt(string? value, int defaultValue, int minimum, int maximum, out int result)
    {
        result = defaultValue;
        if (!string.IsNullOrWhiteSpace(value) && !int.TryParse(value.Trim().Trim('"'), out result))
            return false;
        return result >= minimum && result <= maximum;
    }

    private static bool ParseBoolean(string? value, bool defaultValue) => string.IsNullOrWhiteSpace(value) ? defaultValue :
        bool.TryParse(value.Trim().Trim('"'), out bool result) ? result : defaultValue;

    private static string? GetOptional(IReadOnlyDictionary<string, string> map, string key) =>
        map.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value) ? value.Trim().Trim('"') : null;

    private static Dictionary<string, string> ParseArgs(string[] args)
    {
        var map = new Dictionary<string, string>(args.Length / 2, StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < args.Length; index++)
        {
            if (args[index].StartsWith("--", StringComparison.Ordinal) && index + 1 < args.Length)
                map[args[index]] = args[++index];
        }
        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine($"Soenneker.Gen.Razor.ImageOptimizer.Webp: {message}");
        return 1;
    }
}
