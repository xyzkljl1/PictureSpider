using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PictureSpider.Pawchive
{
    public enum PostVersionRule
    {
        None,
        TitlePriority,
        ArchiveLanguageSuffix
    }

    public record PostVersionSelection(string Id, string BodyTitle, int? Priority, bool PassesVersionFilter);

    // 只返回判定结果，不读取数据库、不修改作品状态或下载队列。
    public static class PostDownloadPolicy
    {
        private const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        // 仅提取两端连续的括号说明，正文中间的括号不参与识别。
        private const string content = @"[^【】\[\]［］()（）〔〕「」]*";
        private const string annotation = @"(?<annotation>【" + content + @"】|\[" + content + @"\]|［" + content
            + @"］|\(" + content + @"\)|（" + content + @"）|〔" + content + @"〕|「" + content + @"」)";
        private static readonly Regex edges = new(@"\A\s*(?:" + annotation + @"\s*)+|\s*(?:" + annotation + @"\s*)+\z");

        // 共用同一正则的规则合并计分，不同正则按顺序尝试，取第一个有效结果。
        public static readonly (Regex Pattern, string[] Keywords, Func<Match, int?> PlanPriority, int? DownloadPriority,
            Func<string, DateTime?, string> GetPrefix)[] TitlePriorityRules =
        {
            (edges, new[] { @"(?<![\d.,])1000円", "プラン" }, _ => 30, null, null),
            (edges, new[] { @"(?<![\d.,])500円", "プラン" }, _ => 20, null, null),
            (edges, new[] { "全体公開" }, _ => 10, null, null),
            (edges, new[] { "一括ダウンロード" }, null, 1, null),
            (edges, new[] { "個別ダウンロード" }, null, 0, null),
            (new Regex(@"-\s*(?:(?<amount>[0-9]+)\s*\$\s*Tier|Tier\s*(?<amount>[0-9]+)\s*\$)\s*\z", options),
                Array.Empty<string>(), match => int.TryParse(match.Groups["amount"].Value, out var amount) ? amount : null, null,
                (title, published) => DateTimeFormatInfo.InvariantInfo.MonthNames.Any(month => month.Length > 0
                    && title.Equals($"{month}'s Rewards Links", StringComparison.OrdinalIgnoreCase))
                    ? published?.Year.ToString() : "")
        };

        // 旧帖仅作为比较依据，只返回待判断帖子的结果。
        public static List<PostVersionSelection> SelectPosts(IEnumerable<(string Id, string Title, DateTime? PublishedAt)> posts,
            PostVersionRule versionRule, IReadOnlySet<string> pendingIds)
        {
            var rules = TitlePriorityRules.GroupBy(x => (x.Pattern, x.GetPrefix)).ToArray();
            var result = new List<(string Id, (Regex Rule, string Prefix, string BodyTitle) Key, int? Priority)>();
            foreach (var post in posts)
            {
                (Regex Rule, string Prefix, string BodyTitle) key = (null, "", post.Title);
                if (versionRule != PostVersionRule.TitlePriority || String.IsNullOrEmpty(post.Title))
                {
                    result.Add((post.Id, key, null));
                    continue;
                }
                int? priority = null;
                foreach (var group in rules)
                {
                    var markers = group.Key.Pattern.Matches(post.Title);
                    if (markers.Count == 0)
                        continue;
                    var plans = new HashSet<int>();
                    var downloads = new HashSet<int>();
                    var recognized = new List<Capture>();
                    var ambiguous = false;
                    foreach (Match match in markers)
                    {
                        // 有括号时逐段检查内容，否则正则已匹配完整的版本标记。
                        var parts = match.Groups["annotation"];
                        foreach (Capture part in (parts.Success ? parts : match.Groups[0]).Captures)
                        {
                            var text = parts.Success ? Regex.Replace(part.Value.Substring(1, part.Length - 2)
                                .Normalize(NormalizationForm.FormKC), @"\s+", "") : "";
                            var matches = group.Where(x => x.Keywords.All(keyword => Regex.IsMatch(text, keyword, options))).ToList();
                            var remaining = text;
                            foreach (var rule in matches)
                                foreach (var keyword in rule.Keywords)
                                    remaining = Regex.Replace(remaining, keyword, "", options);
                            remaining = Regex.Replace(remaining, @"以上|限定|ver\.?|用|[\p{P}]", "", options);
                            if (matches.Count == 0 || remaining.Length > 0)
                            {
                                // 未知档次、形式或预览说明不参与淘汰；普通正文括号原样保留。
                                if (matches.Count > 0 || Regex.IsMatch(text,
                                    @"プラン|ダウンロード|形式|sample|preview|\d[\d.,]*円", options))
                                    ambiguous = true;
                                continue;
                            }
                            foreach (var rule in matches)
                            {
                                if (rule.PlanPriority?.Invoke(match) is int plan)
                                    plans.Add(plan);
                                if (rule.DownloadPriority.HasValue)
                                    downloads.Add(rule.DownloadPriority.Value);
                            }
                            recognized.Add(part);
                        }
                    }
                    if (ambiguous || plans.Count != 1 || downloads.Count > 1)
                        continue;
                    var body = post.Title;
                    foreach (var part in recognized.OrderByDescending(x => x.Index))
                        body = body.Remove(part.Index, part.Length);
                    body = body.Trim();
                    var getPrefix = group.Key.GetPrefix;
                    var prefix = getPrefix == null ? "" : getPrefix(body, post.PublishedAt);
                    if (body.Length == 0 || prefix == null)
                        continue;
                    key = (group.Key.Pattern, prefix, body);
                    priority = plans.Single() + downloads.SingleOrDefault();
                    break;
                }
                // 前缀与正文分开比较，避免与原本就带年份的标题冲突。
                result.Add((post.Id, key, priority));
            }

            var highestPriorities = result.Where(x => x.Priority.HasValue)
                .GroupBy(x => x.Key)
                .ToDictionary(x => x.Key, x => x.Max(p => p.Priority.Value));
            return result.Where(x => pendingIds.Contains(x.Id))
                .Select(x => new PostVersionSelection(x.Id,
                    x.Key.Prefix.Length == 0 ? x.Key.BodyTitle : $"{x.Key.Prefix} {x.Key.BodyTitle}", x.Priority,
                    !x.Priority.HasValue || x.Priority.Value == highestPriorities[x.Key]))
                .ToList();
        }

        public static HashSet<Work> GetSkippedLanguageArchives(IEnumerable<Work> works)
        {
            var versions = from work in works
                           where work.Ext == ".zip"
                           let name = Path.GetFileNameWithoutExtension(work.name)
                           let split = name.LastIndexOf('_')
                           where split > 0
                           let language = name.Substring(split + 1).ToUpperInvariant()
                           where language is "CN" or "EN" or "JP" or "KR"
                           select new { work, title = name.Substring(0, split), language };
            return versions.GroupBy(x => x.title, StringComparer.OrdinalIgnoreCase)
                .Where(group => group.Select(x => x.language).Distinct().Skip(1).Any())
                .SelectMany(group => group.Where(x => x.language != "CN").Select(x => x.work)).ToHashSet();
        }

        // 每个附件独立检查，不影响同帖的图片、视频或其它附件。
        public static async Task<(bool success, bool isImageArchive)> CheckImageArchive(string name, string urlPath,
            Func<string, string, CancellationToken, Task<(bool success, List<RemoteArchiveEntry> entries)>> readArchiveEntries,
            CancellationToken cancellationToken = default)
        {
            var ext = Path.GetExtension(name ?? "").ToLowerInvariant();
            if (!ext.IsZip())
                return (true, false);
            if (String.IsNullOrWhiteSpace(urlPath))
            {
                Console.Error.WriteLine($"[Paw] Attachment has no path: {name}");
                return (false, false);
            }
            var url = $"https://file.{Server.baseHost}/data{urlPath}?f={Uri.EscapeDataString(name)}";
            var check = await readArchiveEntries(url, ext, cancellationToken);
            if (!check.success || check.entries is null)
            {
                Console.Error.WriteLine($"[Paw] Can't classify image archive: {name}");
                return (false, false);
            }
            return (true, IsImageOnlyArchive(check.entries));
        }

        internal static Func<List<RemoteArchiveEntry>, bool> GetGoogleDriveZipFilter(User.DownloadExternalWorkType mode) => mode switch
        {
            User.DownloadExternalWorkType.GoogleDriveImageZip => IsImageOnlyArchive,
            User.DownloadExternalWorkType.GoogleDriveMediaZip => IsMediaArchive,
            _ => null
        };

        internal static bool IsImageFile(string path) =>
            Util.imageExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        internal static bool IsMediaFile(string path) =>
            IsImageFile(path) || Util.videoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

        // 预检保留原有的区域性小写转换，解压直接按原路径匹配。
        internal static bool IsImageOnlyArchive(List<RemoteArchiveEntry> entries) =>
            entries.Any(x => !x.IsDirectory && IsImageFile(x.FullName?.ToLower())) && entries.All(x => !x.IsEncrypted
                && (x.IsDirectory || IsImageFile(x.FullName?.ToLower())
                    || string.Equals(Path.GetExtension(x.FullName), ".txt", StringComparison.OrdinalIgnoreCase)));

        internal static bool IsMediaArchive(List<RemoteArchiveEntry> entries) =>
            !entries.Any(x => x.IsEncrypted) && entries.Any(x => !x.IsDirectory && IsMediaFile(x.FullName?.ToLower()));
    }
}
