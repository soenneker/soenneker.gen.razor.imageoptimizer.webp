using System;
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

        string[] sourceExtensions = GetOptional(map, "--sourceExtensions") is { } configured
            ? ParseList(configured)
            : ["png", "jpg", "jpeg"];
        for (int i = 0; i < sourceExtensions.Length; i++)
            sourceExtensions[i] = sourceExtensions[i].TrimStart('.');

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
        string settings = $"{quality}|{effort}|{lossless}|{stripMetadata}|{wwwRoot}|{outputRoot}|{string.Join(';', sourceExtensions)}|{typeof(ImageOptimizerWebpWriteRunner).Assembly.ManifestModule.ModuleVersionId}";
        string? previousSettings = (await _fileUtil.Exists(settingsPath))
            ? await _fileUtil.Read(settingsPath, cancellationToken: cancellationToken)
            : null;
        int result = await Optimize(wwwRoot, outputRoot, sourceExtensions, options,
            force || !string.Equals(settings, previousSettings, StringComparison.Ordinal), failOnError, cancellationToken);
        if (result == 0 && failOnError && !string.Equals(settings, previousSettings, StringComparison.Ordinal))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            await _fileUtil.WriteAtomically(settingsPath, settings, cancellationToken: cancellationToken);
        }
        return result;
    }

    private async ValueTask<int> Optimize(string wwwRoot, string? outputRoot, IReadOnlyCollection<string> sourceExtensions,
        WebpOptions options, bool force, bool failOnError, CancellationToken cancellationToken)
    {
        var extensions = new HashSet<string>(sourceExtensions.Count, StringComparer.OrdinalIgnoreCase);
        foreach (string extension in sourceExtensions) extensions.Add("." + extension);
        var extensionLookup = extensions.GetAlternateLookup<ReadOnlySpan<char>>();
        string[] files = await _fileUtil.GetAllFileNamesInDirectoryRecursively(wwwRoot, log: false, cancellationToken);
        string[] sources = files.Where(path => extensionLookup.Contains(Path.GetExtension(path.AsSpan()))).ToArray();
        for (int i = 1; i < sources.Length; i++)
        {
            if (StringComparer.OrdinalIgnoreCase.Compare(sources[i - 1], sources[i]) <= 0)
                continue;

            // Preserve input order for paths differing only by case.
            sources = sources.Order(StringComparer.OrdinalIgnoreCase).ToArray();
            break;
        }

        var generated = 0;
        var skipped = 0;
        var failed = 0;
        var claimedOutputs = new Dictionary<string, string>(sources.Length, StringComparer.OrdinalIgnoreCase);

        foreach (string source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string output = GetOutputPath(source, wwwRoot, outputRoot);

            if (string.Equals(source, output, StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                await Console.Error.WriteLineAsync(
                    $"Refusing to overwrite source image '{source}'. Remove 'webp' from ImageOptimizerWebpSourceExtensions.");
                if (failOnError)
                    return 1;
                continue;
            }

            if (!claimedOutputs.TryAdd(output, source) &&
                !string.Equals(source, claimedOutputs[output], StringComparison.OrdinalIgnoreCase))
            {
                failed++;
                await Console.Error.WriteLineAsync($"Output collision: '{source}' and '{claimedOutputs[output]}' both map to '{output}'.");
                if (failOnError)
                    return 1;
                continue;
            }

            if (!force && await IsUpToDate(source, output, cancellationToken))
            {
                skipped++;
                continue;
            }

            string outputDirectory = Path.GetDirectoryName(output)!;
            await _directoryUtil.Create(outputDirectory, log: false, cancellationToken);
            string temporaryOutput = Path.Combine(outputDirectory, $".{Path.GetFileName(output)}.{Guid.NewGuid():N}.tmp.webp");

            try
            {
                await _libvipsUtil.ConvertToWebp(source, temporaryOutput, options, cancellationToken);
                await _fileUtil.Move(temporaryOutput, output, log: false, cancellationToken);
                generated++;
                Console.WriteLine($"Optimized {Path.GetRelativePath(wwwRoot, source)} -> {output}");
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                failed++;
                await Console.Error.WriteLineAsync($"Failed to optimize '{source}' as WebP: {exception.Message}");
                if (failOnError)
                    return 1;
            }
            finally
            {
                await _fileUtil.TryDelete(temporaryOutput, log: false, CancellationToken.None);
            }
        }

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
