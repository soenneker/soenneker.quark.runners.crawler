using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AngleSharp.Dom;
using AngleSharp.Html;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;
using Microsoft.Playwright;
using Soenneker.Git.Util.Abstract;
using Soenneker.Node.Util.Abstract;
using Soenneker.Playwrights.Crawler.Abstract;
using Soenneker.Playwrights.Crawler.Dtos;
using Soenneker.Playwrights.Crawler.Enums;
using Soenneker.Quark.Runners.Crawler.Utils.Abstract;
using Soenneker.Utils.Directory.Abstract;
using Soenneker.Utils.Environment;
using Soenneker.Utils.File.Abstract;
using Soenneker.Utils.Path.Abstract;
using Soenneker.Utils.Process.Abstract;

namespace Soenneker.Quark.Runners.Crawler.Utils;

public sealed class FileOperationsUtil : IFileOperationsUtil
{
    private const int PageReadinessTimeoutMs = 60_000;
    private const int MaxPageReadinessAttempts = 3;

    private readonly ILogger<FileOperationsUtil> _logger;
    private readonly IGitUtil _gitUtil;
    private readonly INodeUtil _nodeUtil;
    private readonly IPlaywrightCrawler _playwrightCrawler;
    private readonly IPathUtil _pathUtil;
    private readonly IDirectoryUtil _directoryUtil;
    private readonly IFileUtil _fileUtil;
    private readonly IProcessUtil _processUtil;

    public FileOperationsUtil(ILogger<FileOperationsUtil> logger, IGitUtil gitUtil, INodeUtil nodeUtil, IPlaywrightCrawler playwrightCrawler,
        IPathUtil pathUtil, IDirectoryUtil directoryUtil, IFileUtil fileUtil, IProcessUtil processUtil)
    {
        _logger = logger;
        _gitUtil = gitUtil;
        _nodeUtil = nodeUtil;
        _playwrightCrawler = playwrightCrawler;
        _pathUtil = pathUtil;
        _directoryUtil = directoryUtil;
        _fileUtil = fileUtil;
        _processUtil = processUtil;
    }

    public async ValueTask Process(CancellationToken cancellationToken)
    {
        string tempRoot = await _pathUtil.GetUniqueTempDirectory("soenneker-quark-runners-crawler", true, cancellationToken);

        try
        {
            string crawledRepositoryDirectory = Path.Combine(tempRoot, "soenneker-quark-crawled");
            string componentsRepositoryDirectory = Path.Combine(tempRoot, "soenneker-quark-crawled-components");
            string crawlDirectory = Path.Combine(tempRoot, "crawl");
            string extractedDirectory = Path.Combine(tempRoot, "extracted");

            await CloneRepository(Constants.CrawledRepository, crawledRepositoryDirectory, cancellationToken);
            await CloneRepository(Constants.ComponentsRepository, componentsRepositoryDirectory, cancellationToken);

            await Crawl(crawlDirectory, cancellationToken);
            string crawlContentDirectory = await GetCrawlContentDirectory(crawlDirectory, cancellationToken);

            // Validate extraction before replacing or publishing either generated repository.
            await ExtractPreviewFamilies(crawlContentDirectory, extractedDirectory, cancellationToken);

            await ReplaceRepositoryContents(crawledRepositoryDirectory, crawlContentDirectory, cancellationToken);
            await ReplaceRepositoryContents(componentsRepositoryDirectory, extractedDirectory, cancellationToken);

            await CommitAndPush(crawledRepositoryDirectory, cancellationToken);
            await CommitAndPush(componentsRepositoryDirectory, cancellationToken);
        }
        finally
        {
            try
            {
                await _directoryUtil.DeleteIfExists(tempRoot, CancellationToken.None);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Could not remove temporary crawler directory {TempRoot}", tempRoot);
            }
        }
    }

    private async ValueTask CloneRepository(string repositoryUrl, string targetDirectory, CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cloning {RepositoryUrl} into {TargetDirectory}", repositoryUrl, targetDirectory);
        await _gitUtil.Clone(repositoryUrl, targetDirectory, cancellationToken: cancellationToken);
    }

    private async ValueTask Crawl(string crawlDirectory, CancellationToken cancellationToken)
    {
        var options = new PlaywrightCrawlOptions
        {
            Url = Constants.ComponentsUrl,
            SaveDirectory = crawlDirectory,
            Mode = PlaywrightCrawlMode.Full,
            MaxDepth = 10,
            MaxPages = 500,
            SameHostOnly = true,
            PrettyPrintHtml = true,
            ClearSaveDirectory = true,
            OverwriteExistingFiles = true,
            ContinueOnPageError = false,
            Headless = true,
            UseStealth = true,
            NavigationTimeoutMs = 60_000,
            PageReadinessHandler = WaitForPageReadiness,
            // Include readiness waits, retry navigations, and backoff in the callback budget.
            ReadinessTimeoutMs = PageReadinessTimeoutMs * MaxPageReadinessAttempts * 2,
            PostNavigationDelayMs = 2_000,
            Policy = new PlaywrightCrawlPolicy
            {
                GlobalMaxConcurrency = 2,
                PerDomainMaxConcurrency = 2,
                PerIpMaxConcurrency = 2,
                MaxRetries = 3
            }
        };

        PlaywrightCrawlResult result = await _playwrightCrawler.Crawl(options, cancellationToken);

        _logger.LogInformation("Crawl complete. PagesVisited: {PagesVisited}, HtmlFilesSaved: {HtmlFilesSaved}", result.PagesVisited, result.HtmlFilesSaved);

        if (result.PagesVisited == 0 || result.HtmlFilesSaved == 0)
            throw new InvalidOperationException("The crawl produced no HTML output; existing generated repositories will not be replaced.");
    }

    private async ValueTask WaitForPageReadiness(IPage page, CancellationToken cancellationToken)
    {
        string url = page.Url;

        for (int attempt = 1; attempt <= MaxPageReadinessAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();

            try
            {
                if (attempt > 1)
                {
                    await page.GotoAsync(url, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = PageReadinessTimeoutMs
                    }).WaitAsync(cancellationToken);
                }

                await using IJSHandle readiness = await page.WaitForFunctionAsync(
                    "() => document.querySelector('#app a[href]') !== null",
                    options: new PageWaitForFunctionOptions { Timeout = PageReadinessTimeoutMs })
                    .WaitAsync(cancellationToken);
                return;
            }
            catch (TimeoutException exception) when (!cancellationToken.IsCancellationRequested)
            {
                if (attempt == MaxPageReadinessAttempts)
                    throw new TimeoutException($"Page {url} did not become ready after {MaxPageReadinessAttempts} attempts.", exception);

                TimeSpan delay = TimeSpan.FromSeconds(5 * attempt);
                _logger.LogWarning(exception,
                    "Page {Url} timed out on readiness attempt {Attempt} of {MaxAttempts}; retrying this page in {DelaySeconds} seconds",
                    url, attempt, MaxPageReadinessAttempts, delay.TotalSeconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    private async ValueTask<string> GetCrawlContentDirectory(string crawlDirectory, CancellationToken cancellationToken)
    {
        string basePathDirectory = Path.Combine(crawlDirectory, Constants.CrawlBasePath);

        if (await _directoryUtil.Exists(basePathDirectory, cancellationToken))
            return basePathDirectory;

        return crawlDirectory;
    }

    private async ValueTask ExtractPreviewFamilies(string crawlDirectory, string extractedDirectory, CancellationToken cancellationToken)
    {
        await _directoryUtil.DeleteIfExists(extractedDirectory, cancellationToken);
        await _directoryUtil.Create(extractedDirectory, cancellationToken: cancellationToken);

        var parser = new HtmlParser();
        var formatter = new PrettyMarkupFormatter();
        int familiesSaved = 0;

        List<string> htmlFiles = await _directoryUtil.GetFilesByExtension(crawlDirectory, ".html", true, cancellationToken);

        foreach (string htmlFile in htmlFiles.OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();

            string html = await _fileUtil.Read(htmlFile, cancellationToken: cancellationToken);
            IDocument document = await parser.ParseDocumentAsync(html, cancellationToken);
            IHtmlCollection<IElement> previews = document.QuerySelectorAll("div[data-slot=\"preview\"]");

            if (previews.Length == 0)
                continue;

            string familyName = GetFamilyName(crawlDirectory, htmlFile);
            string outputPath = Path.Combine(extractedDirectory, familyName + ".html");

            var builder = new StringBuilder(4096);
            builder.AppendLine("<!DOCTYPE html>");
            builder.AppendLine("<html>");
            builder.AppendLine("  <body>");

            using var writer = new StringWriter(new StringBuilder(2048));
            foreach (IElement preview in previews)
            {
                writer.GetStringBuilder().Clear();
                preview.ToHtml(writer, formatter);
                AppendPreview(builder, writer.GetStringBuilder());
                builder.AppendLine();
            }

            builder.AppendLine("  </body>");
            builder.AppendLine("</html>");

            await _fileUtil.Write(outputPath, builder.ToString(), cancellationToken: cancellationToken);
            familiesSaved++;
            _logger.LogInformation("Saved {Count} previews to {Path}", previews.Length, outputPath);
        }

        if (familiesSaved == 0)
            throw new InvalidOperationException(
                $"The crawl of {Constants.ComponentsUrl} produced no component previews (div[data-slot=\"preview\"]). " +
                "The site may not have finished rendering or its preview markup may have changed; neither generated repository will be replaced or pushed.");
    }

    private async ValueTask ReplaceRepositoryContents(string repositoryDirectory, string sourceDirectory, CancellationToken cancellationToken)
    {
        string repositoryRoot = Path.GetFullPath(repositoryDirectory);
        string sourceRoot = Path.GetFullPath(sourceDirectory);
        string gitDirectory = Path.Combine(repositoryRoot, ".git");

        if (!await _directoryUtil.Exists(gitDirectory, cancellationToken))
            throw new InvalidOperationException($"Refusing to replace a directory that is not a Git checkout: {repositoryRoot}");

        if (!await _directoryUtil.Exists(sourceRoot, cancellationToken))
            throw new InvalidOperationException($"Generated source directory does not exist: {sourceRoot}");

        List<string> sourcePaths = await _directoryUtil.GetFilesByExtension(sourceRoot, "", true, cancellationToken);

        if (sourcePaths.Count == 0)
            throw new InvalidOperationException($"Generated source directory is empty; existing repository content will not be deleted: {sourceRoot}");

        List<string> directories = await _directoryUtil.GetAllDirectories(repositoryDirectory, cancellationToken);

        foreach (string directory in directories)
        {
            string fullDirectory = Path.GetFullPath(directory);

            if (!string.Equals(Path.GetDirectoryName(fullDirectory), repositoryRoot, StringComparison.OrdinalIgnoreCase) ||
                Path.GetFileName(fullDirectory).Equals(".git", StringComparison.OrdinalIgnoreCase))
                continue;

            await _directoryUtil.Delete(fullDirectory, cancellationToken);
        }

        List<string> files = await _directoryUtil.GetFilesByExtension(repositoryDirectory, "", false, cancellationToken);

        foreach (string file in files)
        {
            await _fileUtil.Delete(file, cancellationToken: cancellationToken);
        }

        foreach (string sourcePath in sourcePaths)
        {
            string relativePath = Path.GetRelativePath(sourceRoot, sourcePath);
            string destination = Path.GetFullPath(Path.Combine(repositoryRoot, relativePath));
            string repositoryPrefix = repositoryRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;

            if (!destination.StartsWith(repositoryPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Generated path resolves outside the repository checkout: {relativePath}");

            string? destinationDirectory = Path.GetDirectoryName(destination);

            if (!string.IsNullOrWhiteSpace(destinationDirectory))
                await _directoryUtil.Create(destinationDirectory, cancellationToken: cancellationToken);

            await _fileUtil.DeleteIfExists(destination, cancellationToken: cancellationToken);
            await _fileUtil.Copy(sourcePath, destination, cancellationToken: cancellationToken);
        }
    }

    private async ValueTask CommitAndPush(string repositoryDir, CancellationToken cancellationToken)
    {
        string token = EnvironmentUtil.GetVariableStrict("GH__TOKEN");
        string name = EnvironmentUtil.GetVariableStrict("GIT__NAME");
        string email = EnvironmentUtil.GetVariableStrict("GIT__EMAIL");

        await _gitUtil.CommitAndPush(repositoryDir, Constants.CommitMessage, token, name, email, cancellationToken);
    }

    private static string GetFamilyName(string crawlDirectory, string htmlFile)
    {
        // The directory enumerator normally returns direct descendants with the same root prefix.
        ReadOnlySpan<char> relative = htmlFile.StartsWith(crawlDirectory, StringComparison.Ordinal) &&
                                      htmlFile.Length > crawlDirectory.Length && htmlFile[crawlDirectory.Length] == Path.DirectorySeparatorChar
            ? htmlFile.AsSpan(crawlDirectory.Length + 1)
            : Path.GetRelativePath(crawlDirectory, htmlFile);

        ReadOnlySpan<char> name = relative[..^(relative.EndsWith(".") ? 1 : Path.GetExtension(relative).Length)];
        if (name.Length >= 6 && name[^5..].Equals("index", StringComparison.OrdinalIgnoreCase) &&
            (name[^6] == '-' || name[^6] == Path.DirectorySeparatorChar || name[^6] == Path.AltDirectorySeparatorChar))
            name = name[..^6];

        if (name.Equals("index", StringComparison.OrdinalIgnoreCase))
            return "components";

        return string.Create(name.Length, name, static (destination, source) =>
        {
            source.Replace(destination, Path.DirectorySeparatorChar, '-');
            if (Path.AltDirectorySeparatorChar != Path.DirectorySeparatorChar)
                destination.Replace(Path.AltDirectorySeparatorChar, '-');
        });
    }

    private static void AppendPreview(StringBuilder builder, StringBuilder preview)
    {
        var chunks = preview.GetChunks();
        if (chunks.MoveNext() && chunks.Current.Length == preview.Length)
        {
            AppendIndentedBlock(builder, chunks.Current.Span.Trim());
            return;
        }

        char[] buffer = ArrayPool<char>.Shared.Rent(preview.Length);
        try
        {
            preview.CopyTo(0, buffer, 0, preview.Length);
            AppendIndentedBlock(builder, buffer.AsSpan(0, preview.Length).Trim());
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
        }
    }

    private static void AppendIndentedBlock(StringBuilder builder, ReadOnlySpan<char> content)
    {
        foreach (Range range in content.Split('\n'))
        {
            ReadOnlySpan<char> line = content[range];
            if (line.EndsWith("\r"))
                line = line[..^1];

            builder.Append("    ").Append(line).AppendLine();
        }
    }
}
