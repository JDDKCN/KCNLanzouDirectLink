using System.Diagnostics;
using KCNLanzouDirectLink.Core;
using KCNLanzouDirectLink.Models;

namespace KCNLanzouDirectLink.Services;

/// <summary>
/// 加密文件解析服务
/// </summary>
internal class EncryptedFileService : BaseService
{
    /// <summary>
    /// 获取加密文件直链
    /// </summary>
    public async Task<(DownloadState State, string? Url)> GetDirectLinkAsync(string url, string password)
    {
        if (string.IsNullOrEmpty(url))
            return (DownloadState.UrlNotProvided, null);

        if (string.IsNullOrEmpty(password))
            return (DownloadState.PostsignNotFound, null);

        var domainInfo = LanzouDomainParser.ParseUrl(url);
        if (domainInfo == null)
            return (DownloadState.UrlNotProvided, null);

        var pageResult = await GetPasswordPageAsync(url);
        if (pageResult == null)
            return (DownloadState.HtmlContentNotFound, null);

        var (pageHtml, effectiveUrl) = pageResult.Value;

        var ajaxParams = ExtractAjaxParams(pageHtml, domainInfo);
        if (ajaxParams == null)
            return (DownloadState.PostsignNotFound, null);

        var fileInfo = await PostDownProcessAsync(domainInfo, effectiveUrl, ajaxParams, password);
        if (fileInfo == null)
            return (DownloadState.IntermediateUrlNotFound, null);

        if (fileInfo.Status != 1)
        {
            Debug.WriteLine($"[POST downprocess 拒绝] zt={fileInfo.Status}, 提示: {fileInfo.ErrorMessage}");
            return IsPasswordErrorMessage(fileInfo.ErrorMessage)
                ? (DownloadState.PostsignNotFound, null)
                : (DownloadState.IntermediateUrlNotFound, null);
        }

        if (!fileInfo.IsSuccess)
            return (DownloadState.IntermediateUrlNotFound, null);

        var intermediateUrl = BuildDownloadUrl(fileInfo.Domain!, fileInfo.Url!);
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
    /// 获取加密文件详细信息
    /// </summary>
    public async Task<(DownloadState State, LanzouFileInfo? FileInfo)> GetFileInfoAsync(string url, string password)
    {
        if (string.IsNullOrEmpty(url))
            return (DownloadState.UrlNotProvided, null);

        if (string.IsNullOrEmpty(password))
            return (DownloadState.PostsignNotFound, null);

        var domainInfo = LanzouDomainParser.ParseUrl(url);
        if (domainInfo == null)
            return (DownloadState.UrlNotProvided, null);

        try
        {
            var mainHtml = await FetchPageAsync(url);
            if (string.IsNullOrWhiteSpace(mainHtml))
                return (DownloadState.HtmlContentNotFound, null);

            var cleanMainHtml = StripHtmlComments(mainHtml);

            // 若存在 tp 跳转页，则从跳转页提取 AJAX 参数，否则复用主页面
            var tpResult = await TryFollowTpRedirectAsync(cleanMainHtml, url);
            var scriptHtml = tpResult?.Content ?? cleanMainHtml;
            var effectiveUrl = tpResult?.EffectiveUrl ?? url;

            string? fileName = null;
            var ajaxParams = ExtractAjaxParams(scriptHtml, domainInfo);
            if (ajaxParams != null)
            {
                var encryptedInfo = await PostDownProcessAsync(domainInfo, effectiveUrl, ajaxParams, password);
                fileName = encryptedInfo?.FileName;
            }

            var metaDesc = ExtractMetaDescription(cleanMainHtml);

            var fileInfo = new LanzouFileInfo
            {
                Status = 1,
                FileName = fileName ?? "解析失败",
                Size = ExtractFirstValue(
                    cleanMainHtml,
                    @"<div[^>]*class=""n_filesize""[^>]*>(?:文件)?大小：(.*?)</div>",
                    @"(?:文件)?大小：</span>(.*?)<"),
                Uploader = ExtractFirstValue(
                    cleanMainHtml,
                    @"<div[^>]*class=""passwddiv-user""[^>]*>获取<span>(.*?)</span>的文件</div>",
                    @"<span[^>]*class=""user-name""[^>]*>(.*?)</span>"),
                Description = CleanHtmlText(ExtractFirstValue(
                    cleanMainHtml,
                    @"<div[^>]*class=""n_box_des""[^>]*>([\s\S]*?)</div>"))
            };

            if (string.IsNullOrEmpty(fileInfo.Size) && !string.IsNullOrEmpty(metaDesc))
            {
                fileInfo.Size = ExtractFirstValue(metaDesc, @"(?:文件)?大小：(.*?)(?:\||$)");
            }

            var fileInfos = ExtractAllValues(cleanMainHtml, @"<span\s+class=""n_file_infos""[^>]*>(.*?)</span>");
            if (fileInfos.Count >= 1)
                fileInfo.UploadTime = fileInfos[0];
            if (fileInfos.Count >= 2)
                fileInfo.Platform = fileInfos[1];

            if (string.IsNullOrEmpty(fileInfo.FileName)
                && string.IsNullOrEmpty(fileInfo.Size)
                && string.IsNullOrEmpty(fileInfo.UploadTime)
                && string.IsNullOrEmpty(fileInfo.Uploader))
            {
                return (DownloadState.Error, null);
            }

            return (DownloadState.Success, fileInfo);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"获取加密文件信息异常: {ex.Message}");
            return (DownloadState.Error, null);
        }
    }

    /// <summary>
    /// 获取密码页面内容及实际生效的 URL
    /// </summary>
    private async Task<(string Content, string EffectiveUrl)?> GetPasswordPageAsync(string url)
    {
        var content = await FetchPageAsync(url);
        if (content == null)
            return null;

        var tpResult = await TryFollowTpRedirectAsync(content, url);
        if (tpResult != null)
            return tpResult;

        return (content, url);
    }
}