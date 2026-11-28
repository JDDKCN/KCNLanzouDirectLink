using System.Diagnostics;
using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using KCNLanzouDirectLink.Core;
using KCNLanzouDirectLink.Models;

namespace KCNLanzouDirectLink.Services;

/// <summary>
/// 蓝奏云文件解析服务基类
/// </summary>
internal abstract class BaseService : LanzouHttpClient
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// HTML 注释匹配正则
    /// </summary>
    private static readonly Regex HtmlCommentRegex = new(
        @"<!--[\s\S]*?-->",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// Script 标签内容提取正则
    /// </summary>
    private static readonly Regex ScriptBlockRegex = new(
        @"<script\b[^>]*>([\s\S]*?)</script>",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// JS 注释清理正则
    /// </summary>
    private static readonly Regex JsCommentRegex = new(
        @"(""(?:[^""\\]|\\.)*""|'(?:[^'\\]|\\.)*'|`(?:[^`\\]|\\.)*`)|/\*[\s\S]*?\*/|//[^\r\n]*",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// AJAX data 对象块提取正则
    /// </summary>
    private static readonly Regex DataBlockRegex = new(
        @"data\s*:\s*\{([\s\S]*?)\}",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 优先从 $.ajax 的 url 属性提取接口地址
    /// </summary>
    private static readonly Regex AjaxUrlPropertyRegex = new(
        @"url\s*:\s*(['""])((?:https?://[\w.-]+)?/?[^'""]*ajax[a-z0-9_]*\.php(?:\?[^'""]*)?)\1",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// AJAX 接口地址提取正则
    /// </summary>
    private static readonly Regex AjaxPathRegex = new(
        @"(?:https?://[\w.-]+)?/?ajax[a-z0-9_]*\.php(?:\?file=\d+)?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 传统 fid 变量兜底提取正则
    /// </summary>
    private static readonly Regex FidFallbackRegex = new(
        @"(?:var|let|const)?\s*\bfid\s*=\s*['""]?(\d+)['""]?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 字符串拼接形式的 sign 变量追踪正则
    /// </summary>
    private static readonly Regex ConcatSignVarRegex = new(
        @"sign\s*=\s*['""]\s*\+\s*([A-Za-z_$][\w$]*)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 旧版字面量 sign 兜底正则
    /// </summary>
    private static readonly Regex LegacySignLiteralRegex = new(
        @"['""]sign['""]\s*:\s*['""]([^'""]{10,})['""]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 长签名字符串特征兜底正则
    /// </summary>
    private static readonly Regex LongSignTokenRegex = new(
        @"['""]([A-Za-z0-9_\-]{50,})['""]",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// 4 位 websignkey 兜底正则
    /// </summary>
    private static readonly Regex WebSignKeyFallbackRegex = new(
        @"(?<=')(?!(?:post|sign|json|file|data|type|text|html|true|null|down)\b)[a-zA-Z0-9]{4}(?=')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// tp 跳转链接提取正则
    /// </summary>
    private static readonly Regex TpRedirectRegex = new(
        @"<div\s+class=""mh""[^>]*>\s*<a\s+href=""([^""]+)""",
        RegexOptions.IgnoreCase | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// Meta description 提取正则
    /// </summary>
    private static readonly Regex MetaDescriptionRegex = new(
        @"<meta\s+name=['""]description['""]\s+content=['""](.*?)['""]",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// HTML 标签清理正则
    /// </summary>
    private static readonly Regex HtmlTagRegex = new(
        @"<[^>]+>",
        RegexOptions.Compiled,
        RegexTimeout);

    /// <summary>
    /// AJAX 下载参数上下文
    /// </summary>
    protected sealed record AjaxDownloadParams(
        string AjaxUrl,
        string Sign,
        string WebSign,
        string? WebSignKey,
        string? Signs);

    /// <summary>
    /// 发送普通页面 GET 请求
    /// </summary>
    protected async Task<string?> FetchPageAsync(string url, string? refererUrl = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        SetCommonHeaders(request);

        if (!string.IsNullOrEmpty(refererUrl) && Uri.TryCreate(refererUrl, UriKind.Absolute, out var refererUri))
        {
            request.Headers.Referrer = refererUri;
        }

        return await SendRequestWithAntiCrawlerAsync(request);
    }

    /// <summary>
    /// 检测并跟随传统 tp 跳转页
    /// </summary>
    protected async Task<(string Content, string EffectiveUrl)?> TryFollowTpRedirectAsync(
        string htmlContent, string currentUrl)
    {
        var cleanHtml = StripHtmlComments(htmlContent);
        var match = TpRedirectRegex.Match(cleanHtml);
        if (!match.Success)
            return null;

        var tpPath = match.Groups[1].Value;
        if (string.IsNullOrEmpty(tpPath))
            return null;

        if (!Uri.TryCreate(new Uri(currentUrl), tpPath, out var tpUri))
            return null;

        var tpUrl = tpUri.ToString();
        var tpContent = await FetchPageAsync(tpUrl, currentUrl);

        return tpContent != null ? (tpContent, tpUrl) : null;
    }

    /// <summary>
    /// 清理 HTML 注释
    /// </summary>
    protected static string StripHtmlComments(string htmlContent)
    {
        if (string.IsNullOrEmpty(htmlContent))
            return string.Empty;

        return HtmlCommentRegex.Replace(htmlContent, string.Empty);
    }

    /// <summary>
    /// 提取并清洗页面中的 JavaScript 代码
    /// </summary>
    protected static string ExtractCleanScript(string rawHtmlOrJs)
    {
        if (string.IsNullOrWhiteSpace(rawHtmlOrJs))
            return string.Empty;

        var noHtmlComments = StripHtmlComments(rawHtmlOrJs);
        var scriptMatches = ScriptBlockRegex.Matches(noHtmlComments);

        string jsSource;
        if (scriptMatches.Count > 0)
        {
            jsSource = string.Join("\n", scriptMatches.Select(m => m.Groups[1].Value));
        }
        else
        {
            jsSource = noHtmlComments;
        }

        return JsCommentRegex.Replace(
            jsSource, static m => m.Groups[1].Success ? m.Groups[1].Value : string.Empty);
    }

    /// <summary>
    /// 从页面 HTML 或 JS 中动态提取 downprocess 所需参数
    /// </summary>
    protected AjaxDownloadParams? ExtractAjaxParams(string rawHtmlOrJs, LanzouDomainInfo domainInfo)
    {
        if (string.IsNullOrWhiteSpace(rawHtmlOrJs))
            return null;

        try
        {
            var cleanJs = ExtractCleanScript(rawHtmlOrJs);
            if (string.IsNullOrWhiteSpace(cleanJs))
                return null;

            var ajaxPath = ExtractAjaxPath(cleanJs);
            if (string.IsNullOrEmpty(ajaxPath))
            {
                Debug.WriteLine($"未能从脚本中提取到 AJAX 接口路径，脚本片段: {cleanJs[..Math.Min(cleanJs.Length, 500)]}");
                return null;
            }

            var ajaxUrl = ResolveAjaxUrl(domainInfo, ajaxPath);

            // 优先解析包含 downprocess 或 sign 的 data : { ... } 代码块
            string? sign = null;
            string? webSign = null;
            string? webSignKey = null;
            string? signs = null;

            var dataBlock = FindDownloadDataBlock(cleanJs);
            if (dataBlock != null)
            {
                sign = ExtractDataField(cleanJs, dataBlock, "sign");
                webSign = ExtractDataField(cleanJs, dataBlock, "websign");
                webSignKey = ExtractDataField(cleanJs, dataBlock, "websignkey");
                signs = ExtractDataField(cleanJs, dataBlock, "signs");
            }

            // sign 兜底
            if (string.IsNullOrEmpty(sign))
            {
                sign = ExtractSignFallback(cleanJs);
            }

            if (string.IsNullOrEmpty(sign))
            {
                Debug.WriteLine("未能从脚本中提取到有效 Sign");
                return null;
            }

            // websignkey 兜底
            if (string.IsNullOrEmpty(webSignKey))
            {
                var keyMatch = WebSignKeyFallbackRegex.Match(cleanJs);
                if (keyMatch.Success)
                {
                    webSignKey = keyMatch.Value;
                }
            }

            // 页面未定义 websign 时回退为 "2"
            var effectiveWebSign = webSign ?? "2";

            Debug.WriteLine(
                $"提取 AJAX 参数成功: url={ajaxUrl}, signLen={sign.Length}, " +
                $"websign={effectiveWebSign}, websignkey={webSignKey ?? "(null)"}");

            return new AjaxDownloadParams(ajaxUrl, sign, effectiveWebSign, webSignKey, signs);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"提取 AJAX 参数异常: {ex.GetType().Name} - {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// 发起 downprocess POST 请求并解析返回的 JSON
    /// </summary>
    protected async Task<LanzouFileInfo?> PostDownProcessAsync(
        LanzouDomainInfo domainInfo,
        string refererUrl,
        AjaxDownloadParams ajaxParams,
        string? password = null)
    {
        Debug.WriteLine($"[POST downprocess] URL: {ajaxParams.AjaxUrl}");

        var request = new HttpRequestMessage(HttpMethod.Post, ajaxParams.AjaxUrl);
        SetCommonHeaders(request);

        // 移除仅适用于文档导航的请求头，补全 XHR 请求头
        request.Headers.Remove("Upgrade-Insecure-Requests");
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("application/json, text/javascript, */*");
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");

        var refererUri = Uri.TryCreate(refererUrl, UriKind.Absolute, out var parsedReferer)
            ? parsedReferer
            : new Uri(domainInfo.BaseUrl);

        request.Headers.Referrer = refererUri;
        request.Headers.Add("Origin", refererUri.GetLeftPart(UriPartial.Authority));
        request.Headers.Add("Sec-Fetch-Dest", "empty");
        request.Headers.Add("Sec-Fetch-Mode", "cors");

        var ajaxUri = new Uri(ajaxParams.AjaxUrl);
        var isSameOrigin = string.Equals(ajaxUri.Host, refererUri.Host, StringComparison.OrdinalIgnoreCase);
        request.Headers.Add("Sec-Fetch-Site", isSameOrigin ? "same-origin" : "cross-site");

        var postData = new Dictionary<string, string>
        {
            ["action"] = "downprocess",
            ["sign"] = ajaxParams.Sign,
            ["websign"] = ajaxParams.WebSign,
            ["kd"] = "1",
            ["ves"] = "1"
        };

        if (!string.IsNullOrEmpty(ajaxParams.WebSignKey))
        {
            postData["websignkey"] = ajaxParams.WebSignKey;
        }

        if (!string.IsNullOrEmpty(ajaxParams.Signs))
        {
            postData["signs"] = ajaxParams.Signs;
        }

        if (password != null)
        {
            postData["p"] = password;
        }

        var formContent = new FormUrlEncodedContent(postData);
        formContent.Headers.ContentType!.CharSet = string.Empty;
        request.Content = formContent;

        Debug.WriteLine($"[POST downprocess] Data: {string.Join("&", postData.Select(kvp => $"{kvp.Key}={kvp.Value}"))}");

        var content = await SendRequestWithAntiCrawlerAsync(request, postData);
        Debug.WriteLine($"[POST downprocess] Response: {content}");

        if (string.IsNullOrWhiteSpace(content) || !content.TrimStart().StartsWith("{"))
        {
            Debug.WriteLine("downprocess 响应为空或非 JSON 格式");
            return null;
        }

        return ParseDownProcessJson(content);
    }

    /// <summary>
    /// 拼接蓝奏云中间下载链接
    /// </summary>
    protected static string BuildDownloadUrl(string domain, string url)
    {
        var normalizedDomain = domain.TrimEnd('/');

        if (url.StartsWith("?", StringComparison.Ordinal))
            return $"{normalizedDomain}/file/{url}";

        if (url.Length > 50 && !url.Contains('/') && !url.StartsWith("?", StringComparison.Ordinal))
            return $"{normalizedDomain}/file/?{url}";

        return $"{normalizedDomain}/file/{url.TrimStart('/')}";
    }

    /// <summary>
    /// 解析最终直链
    /// <para>注入 down_ip=1 Cookie 后请求 302 重定向</para>
    /// </summary>
    protected async Task<(bool Success, string? Url)> ResolveFinalDirectLinkAsync(string intermediateUrl)
    {
        if (Uri.TryCreate(intermediateUrl, UriKind.Absolute, out var intermediateUri))
        {
            try
            {
                _cookieContainer.Add(
                    new Uri($"{intermediateUri.Scheme}://{intermediateUri.Host}"),
                    new Cookie("down_ip", "1"));
            }
            catch
            {
            }
        }

        return await GetRedirectUrlAsync(intermediateUrl);
    }

    /// <summary>
    /// 判断页面是否为加密页面
    /// </summary>
    protected static bool IsPasswordPage(string htmlContent)
    {
        return htmlContent.Contains("id=\"passwddiv\"", StringComparison.Ordinal)
            || htmlContent.Contains("id=\"pwd\"", StringComparison.Ordinal)
            || htmlContent.Contains("document.getElementById('pwd')", StringComparison.Ordinal);
    }

    /// <summary>
    /// 判断接口错误提示是否属于密码错误/访问拒绝
    /// </summary>
    protected static bool IsPasswordErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("密码") || message.Contains("访问") || message.Contains("错误");
    }

    /// <summary>
    /// 按优先级尝试多个正则，返回第一个非空匹配并做 HTML 实体解码
    /// </summary>
    protected static string ExtractFirstValue(string content, params string[] patterns)
    {
        if (string.IsNullOrEmpty(content))
            return string.Empty;

        foreach (var pattern in patterns)
        {
            var match = Regex.Match(content, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (match.Success && match.Groups.Count > 1)
            {
                var value = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
                if (!string.IsNullOrEmpty(value))
                    return value;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// 提取所有匹配项并做 HTML 实体解码
    /// </summary>
    protected static List<string> ExtractAllValues(string content, string pattern)
    {
        var results = new List<string>();
        if (string.IsNullOrEmpty(content))
            return results;

        var matches = Regex.Matches(content, pattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
        foreach (Match match in matches)
        {
            if (match.Groups.Count > 1)
            {
                results.Add(WebUtility.HtmlDecode(match.Groups[1].Value).Trim());
            }
        }

        return results;
    }

    /// <summary>
    /// 提取页面的 meta description 内容
    /// </summary>
    protected static string ExtractMetaDescription(string htmlContent)
    {
        var match = MetaDescriptionRegex.Match(htmlContent);
        return match.Success ? WebUtility.HtmlDecode(match.Groups[1].Value).Trim() : string.Empty;
    }

    /// <summary>
    /// 清理描述字段中的 HTML 标签并将 br 转为换行
    /// </summary>
    protected static string CleanHtmlText(string rawText)
    {
        if (string.IsNullOrEmpty(rawText))
            return string.Empty;

        var withNewLines = Regex.Replace(rawText, @"<br\s*/?>\s*", "\n", RegexOptions.IgnoreCase);
        var stripped = HtmlTagRegex.Replace(withNewLines, string.Empty);

        return WebUtility.HtmlDecode(stripped).Trim();
    }

    private static string ExtractAjaxPath(string cleanJs)
    {
        // 优先从 url : '...' 属性提取
        var propMatches = AjaxUrlPropertyRegex.Matches(cleanJs);
        foreach (Match match in propMatches)
        {
            var path = match.Groups[2].Value;

            // 排除文件夹接口 filemoreajax.php
            if (!path.Contains("filemore", StringComparison.OrdinalIgnoreCase))
                return path;
        }

        // 匹配脚本中的 ajax*.php
        var pathMatches = AjaxPathRegex.Matches(cleanJs);
        string? withoutQueryFallback = null;
        foreach (Match match in pathMatches)
        {
            var path = match.Value;
            if (path.Contains("filemore", StringComparison.OrdinalIgnoreCase))
                continue;

            if (path.Contains("?file=", StringComparison.OrdinalIgnoreCase))
                return path;

            withoutQueryFallback ??= path;
        }

        if (withoutQueryFallback != null)
            return withoutQueryFallback;

        // 下载脚本，用 fid 拼路径
        if (cleanJs.Contains("downprocess", StringComparison.OrdinalIgnoreCase))
        {
            var fidMatch = FidFallbackRegex.Match(cleanJs);
            if (fidMatch.Success)
                return $"ajaxm.php?file={fidMatch.Groups[1].Value}";
        }

        return string.Empty;
    }

    private static string ResolveAjaxUrl(LanzouDomainInfo domainInfo, string ajaxPath)
    {
        if (ajaxPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || ajaxPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return ajaxPath;
        }

        return $"{domainInfo.BaseUrl.TrimEnd('/')}/{ajaxPath.TrimStart('/')}";
    }

    private static string? FindDownloadDataBlock(string cleanJs)
    {
        var matches = DataBlockRegex.Matches(cleanJs);
        if (matches.Count == 0)
            return null;

        string? signOnlyFallback = null;
        foreach (Match match in matches)
        {
            var block = match.Groups[1].Value;
            if (block.Contains("downprocess", StringComparison.OrdinalIgnoreCase))
                return block;

            if (signOnlyFallback == null && block.Contains("sign", StringComparison.OrdinalIgnoreCase))
                signOnlyFallback = block;
        }

        return signOnlyFallback;
    }

    private static string? ExtractDataField(string cleanJs, string dataBlock, string fieldName)
    {
        var pattern = $@"(?:^|[\{{\s,])(?:(['""]){Regex.Escape(fieldName)}\1|\b{Regex.Escape(fieldName)}\b)\s*:\s*(?:(['""])((?:(?!\2).)*)\2|(\d+)|([A-Za-z_$][\w$]*))";

        var match = Regex.Match(dataBlock, pattern, RegexOptions.IgnoreCase, RegexTimeout);
        if (!match.Success)
            return null;

        // 字符串字面量
        if (match.Groups[2].Success)
            return match.Groups[3].Value;

        // 数字字面量
        if (match.Groups[4].Success)
            return match.Groups[4].Value;

        // 变量引用：在脚本中追踪变量赋值
        if (match.Groups[5].Success)
        {
            var varName = match.Groups[5].Value;
            return ResolveJsVariable(cleanJs, varName);
        }

        return null;
    }

    private static string? ResolveJsVariable(string cleanJs, string varName)
    {
        var varPattern = $@"(?:^|[;,\{{\s])(?:(?:var|let|const)\s+)?{Regex.Escape(varName)}\s*=\s*(?:(['""])((?:(?!\1).)*)\1|(\d+))(?=\s*[;,}}/\r\n]|$)";

        var matches = Regex.Matches(cleanJs, varPattern, RegexOptions.Multiline, RegexTimeout);
        if (matches.Count == 0)
            return null;

        string? emptyFallback = null;
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            var m = matches[i];
            var value = m.Groups[1].Success ? m.Groups[2].Value : m.Groups[3].Value;

            if (!string.IsNullOrEmpty(value))
                return value;

            emptyFallback ??= value;
        }

        return emptyFallback;
    }

    private static string? ExtractSignFallback(string cleanJs)
    {
        // 字符串拼接形式 'sign='+varName
        var concatMatch = ConcatSignVarRegex.Match(cleanJs);
        if (concatMatch.Success)
        {
            var resolved = ResolveJsVariable(cleanJs, concatMatch.Groups[1].Value);
            if (!string.IsNullOrEmpty(resolved))
            {
                Debug.WriteLine($"通过字符串拼接变量提取到 Sign: {resolved}");
                return resolved;
            }
        }

        // 直接匹配 'sign':'...'
        var legacyMatches = LegacySignLiteralRegex.Matches(cleanJs);
        for (int i = legacyMatches.Count - 1; i >= 0; i--)
        {
            var val = legacyMatches[i].Groups[1].Value;
            if (!string.IsNullOrEmpty(val))
            {
                Debug.WriteLine($"通过旧版字面量提取到 Sign: {val}");
                return val;
            }
        }

        // 提取 50 位以上的长签名 token
        var tokenMatches = LongSignTokenRegex.Matches(cleanJs);
        for (int i = tokenMatches.Count - 1; i >= 0; i--)
        {
            var val = tokenMatches[i].Groups[1].Value;
            if (!val.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            {
                Debug.WriteLine($"通过长 Token 特征提取到 Sign: {val}");
                return val;
            }
        }

        return null;
    }

    private static LanzouFileInfo? ParseDownProcessJson(string jsonContent)
    {
        try
        {
            var jsonResponse = JsonNode.Parse(jsonContent);
            if (jsonResponse == null)
                return null;

            int status = 0;
            var ztNode = jsonResponse["zt"];
            if (ztNode != null)
            {
                if (!ztNode.AsValue().TryGetValue<int>(out status)
                    && ztNode.AsValue().TryGetValue<string>(out var strVal))
                {
                    _ = int.TryParse(strVal, out status);
                }
            }

            var domain = jsonResponse["dom"]?.ToString();
            var url = jsonResponse["url"]?.ToString();

            string? fileName = null;
            string? errorMessage = null;
            var infNode = jsonResponse["inf"];

            if (infNode != null)
            {
                var infText = infNode.ToString();
                if (status == 1)
                {
                    if (infText != "0")
                        fileName = infText;
                }
                else
                {
                    errorMessage = infText;
                }
            }

            var fileInfo = new LanzouFileInfo
            {
                Status = status,
                Domain = domain,
                Url = url,
                FileName = fileName,
                ErrorMessage = errorMessage
            };

            Debug.WriteLine($"downprocess JSON 解析成功: zt={fileInfo.Status}, filename={fileInfo.FileName ?? "null"}");
            return fileInfo;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"downprocess JSON 解析失败: {ex.GetType().Name} - {ex.Message}");
            return null;
        }
    }
}