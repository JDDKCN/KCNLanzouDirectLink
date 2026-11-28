using System.Diagnostics;
using System.Text.RegularExpressions;
using KCNLanzouDirectLink.Core;
using KCNLanzouDirectLink.Models;

namespace KCNLanzouDirectLink.Services;

/// <summary>
/// 普通无密码文件解析服务
/// </summary>
internal class NormalFileService : BaseService
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// iframe 标签提取正则
    /// </summary>
    private static readonly Regex IframeTagRegex = new(
        @"<iframe\b[^>]*\bsrc\s*=\s*(['""])([^'""]+)\1[^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 传统直链拼接变量提取正则
    /// </summary>
    private static readonly Regex VkjxldRegex = new(
        @"(?:var|let|const)?\s*\bvkjxld\s*=\s*['""]([^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    private static readonly Regex HyggidRegex = new(
        @"(?:var|let|const)?\s*\bhyggid\s*=\s*['""]([^'""]+)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 获取普通文件直链
    /// </summary>
    public async Task<(DownloadState State, string? Url)> GetDirectLinkAsync(string url)
    {
        if (string.IsNullOrEmpty(url))
            return (DownloadState.UrlNotProvided, null);

        var domainInfo = LanzouDomainParser.ParseUrl(url);
        if (domainInfo == null)
            return (DownloadState.UrlNotProvided, null);

        var mainHtml = await FetchPageAsync(url);
        if (mainHtml == null)
            return (DownloadState.HtmlContentNotFound, null);

        var cleanMainHtml = StripHtmlComments(mainHtml);

        if (IsPasswordPage(cleanMainHtml))
            return (DownloadState.PostsignNotFound, null);

        var intermediateUrl = await ResolveIntermediateUrlAsync(cleanMainHtml, url, domainInfo);
        if (string.IsNullOrEmpty(intermediateUrl))
            return (DownloadState.IntermediateUrlNotFound, null);

        Debug.WriteLine($"中间链接: {intermediateUrl}");

        var (success, finalUrl) = await ResolveFinalDirectLinkAsync(intermediateUrl);
        if (success && !string.IsNullOrEmpty(finalUrl))
        {
            Debug.WriteLine($"最终直链: {finalUrl}");
            return (DownloadState.Success, finalUrl);
        }

        return (DownloadState.FinalUrlNotFound, null);
    }

    /// <summary>
    /// 获取普通文件详细信息
    /// </summary>
    public async Task<(DownloadState State, LanzouFileInfo? FileInfo)> GetFileInfoAsync(string url)
    {
        if (string.IsNullOrEmpty(url))
            return (DownloadState.UrlNotProvided, null);

        if (LanzouDomainParser.ParseUrl(url) == null)
            return (DownloadState.UrlNotProvided, null);

        try
        {
            var htmlContent = await FetchPageAsync(url);
            if (string.IsNullOrWhiteSpace(htmlContent))
                return (DownloadState.HtmlContentNotFound, null);

            var fileInfo = ParseFileInfo(StripHtmlComments(htmlContent));
            return IsValidFileInfo(fileInfo)
                ? (DownloadState.Success, fileInfo)
                : (DownloadState.Error, null);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"获取普通文件信息异常: {ex.Message}");
            return (DownloadState.Error, null);
        }
    }

    /// <summary>
    /// 尝试获取中间下载链接
    /// <para>传统变量 -> iframe 页 -> tp 跳转页 -> 主页面直出 AJAX </para>
    /// </summary>
    private async Task<string?> ResolveIntermediateUrlAsync(string cleanMainHtml, string mainUrl, LanzouDomainInfo domainInfo)
    {
        // 主页面直接包含传统变量
        var traditionalUrl = TryExtractTraditionalUrl(cleanMainHtml);
        if (traditionalUrl != null)
            return traditionalUrl;

        // 尝试解析 iframe 页面
        var iframeUrl = TryExtractDownloadIframeUrl(cleanMainHtml, mainUrl);
        if (iframeUrl != null)
        {
            var iframeHtml = await FetchPageAsync(iframeUrl, mainUrl);
            if (!string.IsNullOrWhiteSpace(iframeHtml))
            {
                var fromIframe = await ExtractIntermediateFromPageAsync(iframeHtml, iframeUrl, domainInfo);
                if (fromIframe != null)
                    return fromIframe;
            }
        }

        // 尝试跟随 tp 跳转页
        var tpResult = await TryFollowTpRedirectAsync(cleanMainHtml, mainUrl);
        if (tpResult != null)
        {
            var fromTp = await ExtractIntermediateFromPageAsync(tpResult.Value.Content, tpResult.Value.EffectiveUrl, domainInfo);
            if (fromTp != null)
                return fromTp;
        }

        // 主页面直接内嵌 AJAX
        return await ExtractIntermediateFromPageAsync(cleanMainHtml, mainUrl, domainInfo);
    }

    /// <summary>
    /// 从目标页面提取中间链接
    /// </summary>
    private async Task<string?> ExtractIntermediateFromPageAsync(string pageHtml, string pageUrl, LanzouDomainInfo domainInfo)
    {
        var ajaxParams = ExtractAjaxParams(pageHtml, domainInfo);
        if (ajaxParams != null)
        {
            var fileInfo = await PostDownProcessAsync(domainInfo, pageUrl, ajaxParams, password: string.Empty);
            if (fileInfo != null && fileInfo.IsSuccess)
            {
                return BuildDownloadUrl(fileInfo.Domain!, fileInfo.Url!);
            }
        }

        return TryExtractTraditionalUrl(pageHtml);
    }

    /// <summary>
    /// 从去注释后的主页面中挑选下载用 iframe 地址
    /// </summary>
    private static string? TryExtractDownloadIframeUrl(string cleanMainHtml, string mainUrl)
    {
        var matches = IframeTagRegex.Matches(cleanMainHtml);
        if (matches.Count == 0)
            return null;

        string? fallbackSrc = null;
        foreach (Match match in matches)
        {
            var fullTag = match.Value;
            var src = match.Groups[2].Value.Trim();
            if (string.IsNullOrEmpty(src) || src.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
                continue;

            // 优先匹配蓝奏云标准下载 iframe 特征
            if (src.Contains("/fn?", StringComparison.OrdinalIgnoreCase)
                || fullTag.Contains("ifr2", StringComparison.OrdinalIgnoreCase)
                || fullTag.Contains("n_downlink", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.TryCreate(new Uri(mainUrl), src, out var preferredUri)
                    ? preferredUri.ToString()
                    : null;
            }

            fallbackSrc ??= src;
        }

        if (fallbackSrc != null && Uri.TryCreate(new Uri(mainUrl), fallbackSrc, out var fallbackUri))
        {
            return fallbackUri.ToString();
        }

        return null;
    }

    /// <summary>
    /// 尝试提取传统 vkjxld + hyggid 拼接链接
    /// </summary>
    private static string? TryExtractTraditionalUrl(string htmlContent)
    {
        if (!htmlContent.Contains("vkjxld", StringComparison.OrdinalIgnoreCase)
            || !htmlContent.Contains("hyggid", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var cleanJs = ExtractCleanScript(htmlContent);
        var vkjxldMatch = VkjxldRegex.Match(cleanJs);
        var hyggidMatch = HyggidRegex.Match(cleanJs);

        if (!vkjxldMatch.Success || !hyggidMatch.Success)
            return null;

        return vkjxldMatch.Groups[1].Value + hyggidMatch.Groups[1].Value;
    }

    /// <summary>
    /// 解析普通页面文件元数据
    /// </summary>
    private static LanzouFileInfo ParseFileInfo(string cleanHtml)
    {
        var metaDesc = ExtractMetaDescription(cleanHtml);

        var fileName = ExtractFirstValue(
            cleanHtml,
            @"<div[^>]*class=""n_box_3fn""[^>]*>(.*?)</div>",
            @"<div[^>]*style=""font[^""]*""[^>]*>(.*?)</div>",
            @"class=""b""[^>]*>[\s\S]*?<span[^>]*>(.*?)</span>",
            @"var\s+filename\s*=\s*['""](.*?)['""]\s*;",
            @"<title>(.*?)\s*-\s*蓝奏云</title>");

        var size = ExtractFirstValue(
            cleanHtml,
            @"<div[^>]*class=""n_filesize""[^>]*>(?:文件)?大小：(.*?)</div>",
            @"(?:文件)?大小：</span>(.*?)(?:<br|<)");

        if (string.IsNullOrEmpty(size) && !string.IsNullOrEmpty(metaDesc))
        {
            size = ExtractFirstValue(metaDesc, @"(?:文件)?大小：(.*?)(?:\||$)");
        }

        var uploader = ExtractFirstValue(
            cleanHtml,
            @"<span[^>]*class=""user-name""[^>]*>(.*?)</span>",
            @"分享用户：</span>\s*<font[^>]*>(.*?)</font>",
            @"分享用户：</span>(.*?)(?:<br|<)");

        var fileInfos = ExtractAllValues(cleanHtml, @"<span[^>]*class=""n_file_infos""[^>]*>(.*?)</span>");
        var uploadTime = fileInfos.Count >= 1
            ? fileInfos[0]
            : ExtractFirstValue(cleanHtml, @"上传时间：</span>(.*?)(?:<br|<)");

        var platform = fileInfos.Count >= 2
            ? fileInfos[1]
            : ExtractFirstValue(cleanHtml, @"运行系统：</span>(.*?)(?:<br|<)");

        var rawDesc = ExtractFirstValue(
            cleanHtml,
            @"<div[^>]*class=""n_box_des""[^>]*>([\s\S]*?)</div>",
            @"文件描述：</span>(?:<br\s*/?>|\s)*([\s\S]*?)(?:<br\s*/?>\s*<span|</div>|\t)");

        var description = CleanHtmlText(rawDesc);
        if (string.IsNullOrEmpty(description) && !string.IsNullOrEmpty(metaDesc))
        {
            description = CleanHtmlText(ExtractFirstValue(metaDesc, @"\|(.*)$"));
        }

        return new LanzouFileInfo
        {
            Status = 1,
            FileName = fileName,
            Size = size,
            UploadTime = uploadTime,
            Uploader = uploader,
            Platform = platform,
            Description = description
        };
    }

    private static bool IsValidFileInfo(LanzouFileInfo fileInfo)
    {
        return !string.IsNullOrEmpty(fileInfo.FileName)
            || !string.IsNullOrEmpty(fileInfo.Size)
            || !string.IsNullOrEmpty(fileInfo.UploadTime)
            || !string.IsNullOrEmpty(fileInfo.Uploader)
            || !string.IsNullOrEmpty(fileInfo.Platform)
            || !string.IsNullOrEmpty(fileInfo.Description);
    }
}