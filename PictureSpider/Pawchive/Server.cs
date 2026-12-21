using Microsoft.AspNetCore.WebUtilities;
using Microsoft.ClearScript.V8;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using PictureSpider;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using SixLabors.ImageSharp.PixelFormats;
using System.Text.RegularExpressions;
using CG.Web.MegaApiClient;
using HtmlAgilityPack;
using Mysqlx.Notice;

namespace PictureSpider.Pawchive
{
    public partial class Server : BaseServerWithBackgroundDB<Database>, IDisposable
    {
        private HttpClient httpClient;
        //api/v1/fanbox/user/7349257/posts-legacy
        public static string baseUrl = "https://pawchive.pw";
        public static string baseHost = "pawchive.pw";
        private string baseAPIUrl = "https://pawchive.pw/api/v1";

        private string download_dir_root = "";
        private string download_dir_tmp = "";
        private string download_dir_fav = "";
        Downloader downloader;
        CookieContainer cookies = new CookieContainer();
        MegaApiClient mega;//从downloader借的mega client，用于访问
        GoogleDriveDownloadQueue googleDriveDownloader;
        HttpArchiveEntriesReader httpArchiveEntriesReader;
        private List<string> downloadQueue = new List<string>();//计划下载的work key,线程不安全,只在RunSchedule里使用
        public Server(Config config):base(config, config.PawchiveConnectStr)
        {
            logPrefix = "Paw";

            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var handler = new HttpClientHandler()
            {
                MaxConnectionsPerServer = 256,
                UseCookies = true,
                CookieContainer = cookies,
                Proxy = new WebProxy(config.ProxyGo, false),
                AutomaticDecompression = DecompressionMethods.All
            };
            handler.ServerCertificateCustomValidationCallback = delegate { return true; };
            httpClient = new HttpClient(handler);
            httpClient.Timeout = new TimeSpan(0, 0, 35);
            // user/posts request 必须使用text/css
            // 使用"text/css,*/*"可以获得response,但是会间歇性403
            httpClient.DefaultRequestHeaders.Accept.ParseAdd("text/css");
            httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8,ja;q=0.7");
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PictureSpider/1.0 (+https://github.com/xyzkljl1/PictureSpider)");
            httpClient.DefaultRequestHeaders.Add("Connection", "keep-alive");
            httpClient.DefaultRequestHeaders.Referrer=new Uri($"{baseUrl}/fanbox/user/7349257");

            download_dir_root = config.PawchiveDownloadDir;
            download_dir_fav = Path.Combine(download_dir_unified_fav, "Pawchive");
            download_dir_tmp = download_dir_root;
            var megaDownloader = new MegaDownloadQueue(config.Proxy, config.Proxy);
            mega = megaDownloader.MegaClient;
            googleDriveDownloader = new GoogleDriveDownloadQueue(config.ProxyGo, config.GoogleDriveApiKey);
            // 实测 Paw 文件服务对原 Chrome UA 和 API 使用的 PictureSpider UA 返回 403，现有 aria2 UA 可正常访问。
            // 目录预检与实际下载共用此值，避免附件能下载但预检被拒绝；与帖子 API 的 UA 分开。
            var downloadUserAgent = "aria2/1.33.0";
            downloader = new Downloader(new Aria2DownloadQueue(Downloader.DownloaderPostfix.Pawchive, config.ProxyGo, baseUrl, 1, _user_agent: downloadUserAgent),megaDownloader,googleDriveDownloader);
            httpArchiveEntriesReader = new HttpArchiveEntriesReader(config.Proxy, baseHost, downloadUserAgent);

            Util.TouchDir(download_dir_root, download_dir_tmp, download_dir_fav);
        }
        public void Dispose()
        {
            httpClient.Dispose();
            googleDriveDownloader.Dispose();
            httpArchiveEntriesReader.Dispose();
        }
        public override Task Init()
        {
#if DEBUG
            _ = Task.Run(() => RunSchedule(false));
#else
            _ = Task.Run(() => RunSchedule(true));
#endif
            return Task.CompletedTask;
        }
        private static bool IsMegaFolderLink(string url) => url.StartsWith("https://mega.nz/folder/", StringComparison.Ordinal);
        private static bool IsGoogleDriveLink(string url) => url.StartsWith("https://drive.google.com/", StringComparison.Ordinal);
        private static bool IsIframelyLink(string url) => url.StartsWith("https://iframely.net/", StringComparison.Ordinal);
        private static IEnumerable<string> GetPostLinks(string content)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(content ?? "");
            var seenMega = new HashSet<string>(StringComparer.Ordinal);
            foreach (var anchor in doc.DocumentNode.Descendants("a"))
            {
                var href = anchor.Attributes["href"];
                if (href is null)
                    continue;
                var url = HtmlEntity.DeEntitize(href.Value);
                var isMegaLink = IsMegaFolderLink(url) || url.StartsWith("https://mega.nz/file/", StringComparison.Ordinal);
                var linkNode = anchor.ParentNode.Name == "strong" && anchor.ParentNode.ChildNodes.Count == 1 ? anchor.ParentNode : anchor;
                if (isMegaLink && !url.Contains('#') && linkNode.NextSibling is HtmlTextNode adjacentText)
                {
                    // 有些帖子把密钥放在链接外，后面还可能紧跟正文。
                    var key = Regex.Match(HtmlEntity.DeEntitize(adjacentText.Text),
                        IsMegaFolderLink(url) ? @"^#[A-Za-z0-9_-]{22}" : @"^#[A-Za-z0-9_-]{43}");
                    if (key.Success)
                        url += key.Value;
                }
                if (!url.StartsWith("https://mega.nz/", StringComparison.Ordinal) || seenMega.Add(url))
                    yield return url;
            }

            foreach (var node in doc.DocumentNode.Descendants().OfType<HtmlTextNode>())
            {
                if (node.ParentNode.Name is "script" or "style")
                    continue;
                var text = HtmlEntity.DeEntitize(node.Text);
                foreach (Match match in Regex.Matches(text, @"https://mega\.nz/(?:file|folder)/[A-Za-z0-9_-]+#[A-Za-z0-9_-]+(?:/(?:file|folder)/[A-Za-z0-9_-]+)*"))
                    if (seenMega.Add(match.Value))
                        yield return match.Value;
            }
        }
        private async Task<bool> ParseGroupContent(WorkGroup workGroup)
        {
            var mode = workGroup.user.dowloadExternalWorks;
            bool googleDriveZip = mode is User.DownloadExternalWorkType.GoogleDriveImageZip
                or User.DownloadExternalWorkType.GoogleDriveMediaZip;
            bool megaImages = mode == User.DownloadExternalWorkType.MegaImages;
            bool hasMegaImageSource = false;
            // 补录另一下载源时保留旧编号，避免同名文件覆盖已有外链文件。
            var index = (database.ExternalWorks.Where(x => (x.workGroup.id == workGroup.id || x.workGroup.parentId == workGroup.id)
                && x.workGroup.user.service == workGroup.service && x.type != ExternalWork.ExternalWorkType.MegaFolderReference)
                .Max(x => (int?)x.index) ?? 0) + 1;
            // 先处理原有直链，避免中转请求失败时跳过同帖直链。
            foreach (var postLink in GetPostLinks(workGroup.desc).OrderBy(IsIframelyLink))
            {
                try
                {
                    var url = postLink;
                    if (IsIframelyLink(postLink))
                    {
                        if (!Uri.TryCreate(postLink, UriKind.Absolute, out var frameUri))
                            continue;
                        var frame = new HtmlDocument();
                        frame.LoadHtml(await httpClient.GetStringAsync(frameUri));
                        var canonical = frame.DocumentNode.SelectSingleNode("//meta[@name='canonical']");
                        url = HtmlEntity.DeEntitize(canonical?.GetAttributeValue("content", "") ?? "");
                    }
                    var files = new List<(string id, string name, string url, long? size)>();
                    var type = ExternalWork.ExternalWorkType.Mega;
                    //包含一个mega文件夹
                    //patreon/user/3659577/post/117461502/revision/9878902
                    //<p><img src=\"/05/68/0568e59bd4bfdea28e3b3183046b81668dc841dfd5bcdc847612248a161138f2.webp\"></p><p>Hi guys!</p><p><a href=\"https://mega.nz/folder/CRR1FKwK#TvDSfT70WLo16AppXzIBtQ\" rel=\"noopener noreferrer\">DOWNLOAD</a>&nbsp;(Watermark-free)</p>
                    if ((megaImages || mode == User.DownloadExternalWorkType.ExternalVideos) && IsMegaFolderLink(url))//Mega folder
                    {
                        hasMegaImageSource = megaImages;
                        var rootUri = new Uri(url);
                        foreach (var meganode in await mega.GetNodesFromLinkAsync(rootUri))//GetNodesFromLinkAsync是递归的
                            if (meganode.Type == NodeType.File && (megaImages
                                ? meganode.Name.IsImage() : Path.GetExtension(meganode.Name).IsVideo()))
                                files.Add((meganode.Id, meganode.Name, GetMegaLink(meganode, rootUri).AbsoluteUri, meganode.Size));
                    }
                    else if ((googleDriveZip || mode == User.DownloadExternalWorkType.ExternalVideos) && IsGoogleDriveLink(url))
                    {
                        type = ExternalWork.ExternalWorkType.GoogleDrive;
                        foreach (var file in await googleDriveDownloader.GetFilesAsync(url))
                        {
                            if (googleDriveZip)
                            {
                                if (!Path.GetExtension(file.name).IsZip())
                                    continue;
                                var check = await googleDriveDownloader.CheckZipAsync(file.url, PostDownloadPolicy.GetGoogleDriveZipFilter(mode));
                                if (!check.success)
                                    return false;
                                if (check.accepted)
                                    files.Add(file);
                            }
                            else if (Path.GetExtension(file.name).ToLowerInvariant().IsVideo())
                                files.Add(file);
                        }
                    }
                    //单个mega文件 patreon/user/8693043/post/75248472
                    //<p><br></p><p>Dropbox</p><p><a href=\"https://www.dropbox.com/s/fzgnbgsrrxpohv0/55.Nilou%20%28audio%20update%29%202160p.mp4?dl=0\" rel=\"nofollow noopener\" target=\"_blank\">https://www.dropbox.com/s/fzgnbgsrrxpohv0/55.Nilou%20%28audio%20update%29%202160p.mp4?dl=0</a></p><p>MEGA</p><p><a href=\"https://mega.nz/file/YGI0jSzK#A-ZKPcngj9YkWDeo43JfK5o-rIh1Xniz0OSq08XMhU0\" rel=\"nofollow noopener\" target=\"_blank\">https://mega.nz/file/YGI0jSzK#A-ZKPcngj9YkWDeo43JfK5o-rIh1Xniz0OSq08XMhU0</a> </p>
                    else if ((megaImages || mode == User.DownloadExternalWorkType.ExternalVideos) && postLink.StartsWith("https://mega.nz/file/"))
                    {
                        var link = new Uri(url);
                        var node = await mega.GetNodeFromLinkAsync(link);
                        if (node is null)
                            continue;
                        var ext = Path.GetExtension(node.Name ?? "");
                        if (megaImages)
                        {
                            if (!ext.IsZip())
                                continue;
                            var check = await httpArchiveEntriesReader.CheckMegaImageArchive(node, link);
                            if (!check.success)
                                return false;
                            if (!check.imagesOnly)
                                continue;
                            hasMegaImageSource = true;
                        }
                        else if (!ext.IsVideo())
                            continue;
                        files.Add((node.Id, node.Name, url, node.Size));
                    }
                    if (files.Count == 0)
                        continue;
                    files = files.DistinctBy(x => x.id).ToList();
                    var ids = files.Select(x => x.id).ToList();
                    var existingWorks = await database.ExternalWorks.Where(x => x.type == type && ids.Contains(x.id))
                        .ToDictionaryAsync(x => x.id);
                    var pendingFiles = files.Where(x => !existingWorks.TryGetValue(x.id, out var work) ||
                        (!work.DettachDownloaded && !File.Exists(Path.Combine(download_dir_tmp, work.TmpSubPath)))).ToList();
                    // 单个外链先完整统计，再写入记录，避免超限时已经加入了部分文件。
                    if (pendingFiles.Any(x => x.size is null || x.size < 0))
                    {
                        LogError($"ExternalWork size unavailable {workGroup.service}/{workGroup.id}: {url}");
                        continue;
                    }
                    var totalSize = pendingFiles.Sum(x => (decimal)x.size.Value);
                    const int maxFiles = 300;
                    if (pendingFiles.Count > maxFiles || totalSize > 5L * 1024 * 1024 * 1024)
                    {
                        LogError($"ExternalWork limit exceeded {workGroup.service}/{workGroup.id}: {pendingFiles.Count} files, {totalSize} bytes (max {maxFiles} files / 5 GiB), {url}");
                        continue;
                    }
                    foreach (var file in files)
                    {
                        if (existingWorks.ContainsKey(file.id))
                            continue;
                        database.ExternalWorks.Add(new ExternalWork
                        {
                            url = file.url,
                            id = file.id,
                            type = type,
                            name = file.name,
                            index = index++,
                            workGroup = workGroup
                        });
                        await database.SaveChangesAsync();
                    }
                }
                catch (GoogleDriveResourceUnavailableException e)
                {
                    LogError($"Invalid ExternalWork {workGroup.service}/{workGroup.id}: {e.Message}");
                }
                catch (CG.Web.MegaApiClient.ApiException e) when (
                    e.ApiResultCode == ApiResultCode.ResourceNotExists ||
                    e.ApiResultCode == ApiResultCode.ResourceExpired ||
                    e.ApiResultCode == ApiResultCode.AccessDenied ||
                    e.ApiResultCode == ApiResultCode.CryptographicError ||
                    e.ApiResultCode == ApiResultCode.ResourceAdministrativelyBlocked ||
                    e.ApiResultCode == ApiResultCode.BadArguments)
                {
                    if (e.ApiResultCode == ApiResultCode.ResourceNotExists || e.ApiResultCode == ApiResultCode.ResourceExpired)
                        Log($"Invalid ExternalWork {workGroup.service}/{workGroup.id}: {e.Message}");
                    else
                        LogError($"Invalid ExternalWork {workGroup.service}/{workGroup.id}: {e.Message}");
                }
                catch (Exception e)
                {
                    LogError($"Fail ParseGroupContent {workGroup.id}: {e.Message}");
                    if (megaImages && (e is HttpRequestException or IOException or OperationCanceledException or ApiException))
                        return false;
                    throw;
                }
            }
            // ZIP 会移入非图片子组，父帖沿用来源标记以免回退到附件。
            if (hasMegaImageSource && !workGroup.externalWorks.Any(x => x.IsMegaImage || x.IsMegaFolderReference))
            {
                workGroup.externalWorks.Add(new ExternalWork
                {
                    type = ExternalWork.ExternalWorkType.MegaFolderReference,
                    id = $"{workGroup.service}/{workGroup.id}",
                    workGroup = workGroup
                });
            }
            return true;
        }
        private Uri GetMegaLink(INode node,Uri root)
        {
            if (node.Type == NodeType.File)
                return new Uri($"{root.AbsoluteUri}/file/{node.Id}");
            if (node.Type == NodeType.Directory)
                return new Uri($"{root.AbsoluteUri}/folder/{node.Id}");
            return null;
        }
        //获取作者信息
        private async Task FetchUser(string id,string service)
        {
            var doc =await HttpGetJson($"{baseAPIUrl}/{service}/user/{id}/profile");
            if(doc is null||string.IsNullOrWhiteSpace(doc.Value<string>("name")))//只会fetch已关注的作者，不应出现失败
            {
                LogError($"Can't Fetch User {service}/{id}");
                return;
            }
            var user = database.Users.Where(x => x.id == id && x.service == service).ToList().FirstOrDefault();
            if (user is null)
            {
                user = new User { id = id, service = service };
                database.Users.Add(user);
                //该Server没有推荐/搜索，user都是通过chrome插件或直接操作数据库加入，先有id才会fetch，所以一定存在于数据库中
#if !DEBUG
                throw new TopLevelException("Why?");
#endif
            }
            user.displayId = doc.Value<string>("name");
            user.displayText = doc.Value<string>("public_id");
            if (string.IsNullOrWhiteSpace(user.displayText))
                user.displayText = user.displayId;
            if (string.IsNullOrWhiteSpace(user.displayText))
                user.displayText = user.id;
            user.displayText = user.displayText.ReplaceInvalidCharInFilenameWithReturnValue();//还用做目录名
            await database.SaveChangesAsync();
        }
        //获取该user的作品id并插入数据库
        public async Task<bool> FetchWorkGroupListByUser(User user)
        {
            // 新用户先补全名称，避免等到每周更新，并在下载前确定作者目录。
            if (string.IsNullOrWhiteSpace(user.displayId) || user.displayId == user.id)
                await FetchUser(user.id, user.service);
            //默认是按时间倒序
            var existedWorkGroupIds = new HashSet<string>();
            if (user.workGroups is not null)//减少查询次数
                existedWorkGroupIds = user.workGroups.Where(x => !x.IsChild).Select(x => x.id).ToHashSet();
            int offset = 0;
            int totalCount = int.MaxValue;
            string service = user.service;
            DateTime latest = user.fetchedTime;
            // Pawchive profile 没有 post_count，遇到空页时结束分页。
            do
            {
                var posts = await HttpGetJArray($"{baseAPIUrl}/{user.service}/user/{user.id}/posts?o={offset}");
                if (posts is null)
                {
                    LogError($"Can't Fetch posts of {user.service}/{user.id}>>{offset}");
                    return false;
                }
                if (posts.Count == 0)
                    break;
                offset += posts.Count;
                if (posts.Count < 50)
                    totalCount = offset;
                foreach(var obj in posts)
                {
                    string id = obj.Value<string>("id");
                    DateTime date = obj.Value<DateTime>("published");
                    latest = date > latest ? date : latest;
                    WorkGroup workGroup;
                    if (!existedWorkGroupIds.Contains(id))//只录入新增的group,不考虑更新
                    {
                        workGroup = database.WorkGroups.Add(new WorkGroup
                        {
                            id = id,
                            user = user
                        }).Entity;
                        workGroup.title = obj.Value<string>("title");
                        workGroup.PublishedAt = date == default ? null : date;
                        if (user.downloadCover && obj["file"].ToObject<JObject>().ContainsKey("path"))
                            workGroup.cover =await TryAddWork(obj["file"], service);
                        int index = 1;
                        //work可能重复，例 patreon/user/3659577/post/109256192包含了两张一样的图片
                        foreach (var attachment in obj["attachments"])
                        {
                            var work = await TryAddWork(attachment, service);//如果work已在别的group或该group之前的附件中存在，则忽略
                            if (work is null)
                                continue;
                            work.index = index++;
                            work.workGroup = workGroup;
                        }
                        await SplitNonImageWorks(workGroup);
                    }
                    else if (date<user.fetchedTime)
                    {
                        totalCount = -1;
                        break;
                    }
                }
            }
            while (offset < totalCount);
            user.fetchedTime = latest;
            await database.SaveChangesAsync();
            return true;
        }
        private static bool IsDeferredAttachment(JToken file)
        {
            return file is JObject obj && obj["deferred"] is JValue { Value: true }
                && string.IsNullOrWhiteSpace(obj["path"]?.ToString());
        }
        //如果不存在则添加，存在则返回null
        public async Task<Work> TryAddWork(JToken token, string service)
        {
            if (IsDeferredAttachment(token))
                return null;
            string path = token.Value<string>("path");
            if (database.Works.Count(x => x.urlPath == path && x.service == service) > 0)
                return null;
            var ret = database.Works.Add(new Work { urlPath = path, service = service }).Entity;
            ret.name = token.Value<string>("name");
            if (string.IsNullOrWhiteSpace(ret.name))
                ret.name = Path.GetFileName(path);
            await database.SaveChangesAsync();
            return ret;
        }
        //如果存在则更新name，否则什么都不做
        public async Task UpdateWork(JToken token, string service, bool without_save = true)
        {
            string path = token.Value<string>("path");
            Work ret = database.Works.Where(x => x.urlPath == path && x.service == service).ToList().FirstOrDefault();
            if (ret is null)
                return;
            ret.name = token.Value<string>("name");
            if (!without_save)
                await database.SaveChangesAsync();
        }

        public async Task<JObject> HttpGetJson(string url)
        {
            var r = await HttpGet(url);
            if (r != null)
                return (JObject)JsonConvert.DeserializeObject(r);
            return null;
        }
        public async Task<JArray> HttpGetJArray(string url)
        {
            var r = await HttpGet(url);
            if (r != null)
                return (JArray)JsonConvert.DeserializeObject(r);
            return null;
        }
        public override BaseUser GetUserById(string id)
        {
            var pos = id.IndexOf('/');
            if (pos < 0)
                return null;
            var service = id.Substring(0, pos);
            var userId = id.Substring(pos + 1);
            using var db = NewDbContext(true);
            return db.Users.AsNoTracking().FirstOrDefault(x => x.id == userId && x.service == service);
        }
        protected override async Task<IHasReadFav> FindWorkGroupByDbKey(string key)
        {
            var pos = key.IndexOf('/');
            if (pos < 0)
                return null;
            var service = key.Substring(0, pos);
            var id = key.Substring(pos + 1);
            return await database.WorkGroups.FirstOrDefaultAsync(x => x.id == id && x.user.service == service && !x.isNonImage);
        }
        protected override async Task ApplyPendingUiOperation(PendingUiOperation operation)
        {
            switch (operation.Kind)
            {
                case PendingUiOperationKind.SetBookmarked:
                    {
                        var group = (WorkGroup)await FindWorkGroupByDbKey(operation.TargetKey);
                        if (group is null)
                            return;
                        var value = operation.Value != 0;
                        if (value && group.downloadStatus is not (DownloadStatus.Pending or DownloadStatus.Downloaded))
                            group.downloadStatus = DownloadStatus.Downloading;
                        group.fav = value;
                        return;
                    }
                case PendingUiOperationKind.ResetPageExclusions:
                    {
                        if (await FindWorkGroupByDbKey(operation.TargetKey) is WorkGroup group)
                            foreach (var page in group.GetImagePages())
                                page.excluded = false;
                        return;
                    }
                case PendingUiOperationKind.SetPageExcluded:
                    {
                        var parts = operation.TargetKey.Split(new[] { '|' }, 3);
                        if (parts.Length != 3)
                            return;
                        if (parts[0] == "Work")
                        {
                            var work = await database.Works.FirstOrDefaultAsync(x => x.service == parts[1] && x.urlPath == parts[2]);
                            if (work is not null)
                                work.excluded = operation.Value != 0;
                        }
                        else if (parts[0] == "ExternalWork" && int.TryParse(parts[1], out var type))
                        {
                            var externalWorkType = (ExternalWork.ExternalWorkType)type;
                            var work = await database.ExternalWorks.FirstOrDefaultAsync(x => x.type == externalWorkType && x.id == parts[2]);
                            if (work is not null)
                                work.excluded = operation.Value != 0;
                        }
                        return;
                    }
                case PendingUiOperationKind.SetUserFollowOrQueue:
                    {
                        var pos = operation.TargetKey.IndexOf('/');
                        if (pos < 0)
                            return;
                        var service = operation.TargetKey.Substring(0, pos);
                        var id = operation.TargetKey.Substring(pos + 1);
                        var user = database.Users.Local.FirstOrDefault(x => x.id == id && x.service == service)
                            ?? await database.Users.FirstOrDefaultAsync(x => x.id == id && x.service == service);
                        if (user is null)
                        {
                            user = new User { id = id, service = service };
                            user.displayText = user.displayId = id;
                            database.Users.Add(user);
                        }
                        user.followStatus = (UserFollowQueueStatus)operation.Value;
                        return;
                    }
            }
            await base.ApplyPendingUiOperation(operation);
        }
        public async Task<string> HttpGet(string url)
        {
            return (await HttpGet(url, false)).content;
        }
        private async Task<(string content, bool postNotFound)> HttpGet(string url, bool checkPostNotFound)
        {
            for (int try_ct = 2; try_ct >= 0; --try_ct)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(2));
                    if (string.IsNullOrEmpty(url))
                        throw new ArgumentNullException("url");
                    if (!url.StartsWith("https"))
                        throw new ArgumentException("Not SSL");
                    using (HttpResponseMessage response = await httpClient.GetAsync(url))
                    {
                        if (checkPostNotFound && response.StatusCode == HttpStatusCode.NotFound)
                        {
                            var content = await response.Content.ReadAsStringAsync();
                            if (JToken.Parse(content) is JObject error && error["error"]?.Type == JTokenType.String
                                && error.Value<string>("error") == "Not Found")
                                return (null, true);
                        }
                        //未知错误
                        CheckStatusCode(response);
                        //正常
                        return (await response.Content.ReadAsStringAsync(), false);
                    }
                }
                catch (Exception e)
                {
                    string msg = e.Message;//e.InnerException.InnerException.Message;
                    if (try_ct < 1)
                        LogError(msg + "Re Try " + try_ct.ToString() + " On :" + url);
                    //if (try_ct == 0)
                    //throw;
                }
            }
            return (null, false);
        }
        // 只由串行后台调用；不保存，由抓取调用方连同fetched状态一起提交。
        private async Task SplitNonImageWorks(WorkGroup group)
        {
            database.ChangeTracker.DetectChanges();
            var works = group.works.Where(x => x.Dettached).ToList();
            var externalWorks = group.externalWorks.Where(x => !x.IsMegaFolderReference && x.Dettached).ToList();
            var cover = group.cover;
            var child = group.children.SingleOrDefault(x => x.isNonImage);
            if (works.Count == 0 && externalWorks.Count == 0 && !(cover?.Dettached ?? false))
            {
                if (child is not null)
                    child.fetched = group.fetched;
                return;
            }
            if (child is null)
            {
                child = database.WorkGroups.Add(new WorkGroup
                {
                    id = await database.GetNextChildId(),
                    isNonImage = true,
                    downloadStatus = group.downloadStatus,
                    parent = group,
                    PublishedAt = group.PublishedAt,
                    user = group.user,
                    title = group.title,
                    desc = group.desc,
                    embedUrl = group.embedUrl
                }).Entity;
            }
            child.fetched = group.fetched;
            foreach (var work in works)
                work.workGroup = child;
            foreach (var work in externalWorks)
                work.workGroup = child;
            if (cover?.Dettached == true)
            {
                group.cover = null;
                child.cover = cover;
            }
        }
        //获取illustGroup的content以获取外链
        private async Task FetchWorkGroupDetail(WorkGroup illustGroup)
        {
            var (content, postNotFound) = await HttpGet($"{baseAPIUrl}/{illustGroup.service}/user/{illustGroup.user.id}/post/{illustGroup.id}", true);
            if (postNotFound)
            {
                var groups = new HashSet<WorkGroup> { illustGroup };
                var pending = new Queue<WorkGroup>(groups);
                while (pending.Count > 0)
                    foreach (var child in pending.Dequeue().children)
                        if (groups.Add(child))
                            pending.Enqueue(child);
                var works = groups.SelectMany(x => x.works.Concat(x.cover is null ? Array.Empty<Work>() : new[] { x.cover })).Distinct().ToList();
                var externalWorks = groups.SelectMany(x => x.externalWorks).ToList();
                var allWorks = works.Cast<PawchiveBaseWork>().Concat(externalWorks.Where(x => !x.IsMegaFolderReference)).ToList();
                // 保留收藏、已下载内容，以及仍被其他图组引用的作品。
                if (groups.Any(x => x.fav || (x.isNonImage && x.DettachDownloaded)
                        || (x.IsChild && !x.isNonImage && x.works.Count > 0))
                    || allWorks.Any(x => x.fav || (x.Dettached && x.DettachDownloaded))
                    || works.Any(x => (x.workGroup is not null && !groups.Contains(x.workGroup))
                        || (x.coverGroup is not null && !groups.Contains(x.coverGroup))))
                {
                    Log($"Keep missing post with protected records: {illustGroup.service}/{illustGroup.id}");
                    return;
                }
                var storageName = illustGroup.user.AuthorStorageName;
                var directories = new[]
                {
                    Path.Combine(download_dir_tmp, illustGroup.service, illustGroup.user.id, illustGroup.id),
                    storageName == null
                        ? Path.Combine(download_dir_fav, illustGroup.user.displayText, illustGroup.service, illustGroup.id)
                        : Path.Combine(download_dir_unified_fav, storageName, "pawchive", illustGroup.service, illustGroup.user.id, illustGroup.id)
                };
                var paths = allWorks.SelectMany(work =>
                {
                    var group = work is Work attachment ? attachment.GetGroup : ((ExternalWork)work).workGroup.ParentGroup;
                    var favDirectory = group.user.AuthorStorageName == null ? download_dir_fav : download_dir_unified_fav;
                    return new[]
                    {
                        Path.Combine(download_dir_tmp, work.TmpSubPath),
                        Path.Combine(favDirectory, work.FavSubPath),
                        Path.Combine(download_dir_tmp, Work.GetPreviewPath(work.TmpSubPath)),
                        Path.Combine(favDirectory, Work.GetPreviewPath(work.FavSubPath))
                    };
                });
                if (directories.Any(x => Directory.Exists(x) && Directory.EnumerateFiles(x, "*", SearchOption.AllDirectories).Any())
                    || paths.SelectMany(x => new[] { x, x + ".part", x + ".aria2", x + ".part.aria2" }).Any(File.Exists))
                {
                    Log($"Keep missing post with local files: {illustGroup.service}/{illustGroup.id}");
                    return;
                }
                var keys = allWorks.Select(GetDownloadQueueKey).ToHashSet();
                database.Works.RemoveRange(works);
                database.ExternalWorks.RemoveRange(externalWorks);
                database.WorkGroups.RemoveRange(groups);
                await database.SaveChangesAsync();
                downloadQueue.RemoveAll(keys.Contains);
                PendingDownloadCount = downloadQueue.Count;
                Log($"Deleted missing post: {illustGroup.service}/{illustGroup.id}, {groups.Count} groups");
                return;
            }
            var doc = content is null ? null : (JObject)JsonConvert.DeserializeObject(content);
            if (doc is null || !doc.ContainsKey("id"))
            {
                Log($"Can't Fetch IllustGroup :{illustGroup.id} {illustGroup.service}");
                return;
            }
            var preservedCover = !illustGroup.user.downloadCover ? illustGroup.cover : null;
            database.Works.RemoveRange(illustGroup.works.Where(x => x != preservedCover).ToList());
            illustGroup.works.Clear();
            if (preservedCover is not null && preservedCover.Ext.IsImageExt())
                illustGroup.works.Add(preservedCover);
            await database.SaveChangesAsync();
            illustGroup.fetchedTime = DateTime.Now;
            illustGroup.PublishedAt = doc.Value<DateTime?>("published") ?? illustGroup.PublishedAt;
            illustGroup.previewOnly = doc.Value<bool?>("has_full") == false;
            illustGroup.desc = doc.Value<string>("content");
            illustGroup.embedUrl = doc["embed"]?.Value<string>("url");
            // 图片封面也作为第一页，复用附件的下载和浏览逻辑。
            var file = doc["file"];
            if (illustGroup.user.downloadCover && !String.IsNullOrWhiteSpace(file?.Value<string>("path")) && file.Value<string>("name").IsImage())
            {
                var cover = illustGroup.cover;
                if (cover is null || cover.urlPath != file.Value<string>("path"))
                    cover = await TryAddWork(file, illustGroup.service);
                if (cover is not null)
                {
                    cover.index = 0;
                    cover.workGroup = illustGroup;
                    illustGroup.cover = cover;
                }
            }
            // 预览帖子后来导入时，附件可能发生变化。
            int index = 1;
            var attachments = (doc["attachments"] ?? new JArray()).ToList();
            foreach (var attachment in attachments)
            {
                var work = await TryAddWork(attachment, illustGroup.service);
                if (work is not null)
                {
                    work.index = index;
                    work.workGroup = illustGroup;
                }
                index++;
            }
            bool parsedExternalWorks = true;
            try
            {
                if (illustGroup.user.dowloadExternalWorks == User.DownloadExternalWorkType.KeyZipMega)
                    await ParseKeyZipMega(illustGroup, attachments);
                if (illustGroup.user.dowloadExternalWorks is User.DownloadExternalWorkType.ExternalVideos
                    or User.DownloadExternalWorkType.GoogleDriveImageZip or User.DownloadExternalWorkType.GoogleDriveMediaZip
                    or User.DownloadExternalWorkType.MegaImages)
                    parsedExternalWorks = await ParseGroupContent(illustGroup);
            }
            catch (Exception e)
            {
                illustGroup.fetched = false;
                await SplitNonImageWorks(illustGroup);
                await database.SaveChangesAsync();
                LogError($"Fail ParseExternalWork {illustGroup.service}/{illustGroup.id}: {e.Message}");
                return;
            }
            illustGroup.fetched = parsedExternalWorks;
            await SplitNonImageWorks(illustGroup);
            await database.SaveChangesAsync();
            //Log($"Fetch IllustGroup Done:{illustGroup.id} {illustGroup.title}");
        }
#if DEBUG
        public async Task<bool> DebugDownloadKeyZipMega(string service, string userId, string postId)
        {
            var group = await database.WorkGroups.FirstOrDefaultAsync(x => x.id == postId
                && x.user.id == userId && x.user.service == service && x.parentId == null);
            if (group is null || group.user.dowloadExternalWorks != User.DownloadExternalWorkType.KeyZipMega)
            {
                LogError($"KeyZipMega test requires an existing post with KeyZipMega enabled: {service}/{userId}/{postId}");
                return false;
            }
            // 强制重新读取原帖附件并调用原解析流程，不重建普通图片或改变阅读、收藏状态。
            Log($"KeyZipMega test start: {service}/{userId}/{postId}");
            var post = await HttpGetJson($"{baseAPIUrl}/{service}/user/{userId}/post/{postId}");
            if (post?.Value<string>("id") != postId)
            {
                LogError("KeyZipMega test could not fetch the requested post.");
                return false;
            }
            await ParseKeyZipMega(group, (post["attachments"] ?? new JArray()).ToList());
            await SplitNonImageWorks(group);
            await database.SaveChangesAsync();
            var works = group.externalWorks.Concat(group.children.SelectMany(x => x.externalWorks))
                .Where(x => x.type == ExternalWork.ExternalWorkType.Mega && !x.DettachDownloaded).ToList();
            if (works.Count == 0)
            {
                LogError("KeyZipMega test has no unfinished MEGA archive after parsing; download was not started.");
                return false;
            }
            var keys = works.Select(GetDownloadQueueKey).ToList();
            Log($"KeyZipMega test queued {keys.Count} archives through the normal download pipeline.");
            await ProcessIllustDownloadQueue(keys);
            using var db = NewDbContext(true);
            var ids = works.Select(x => x.id).ToList();
            var completed = await db.ExternalWorks.CountAsync(x => x.type == ExternalWork.ExternalWorkType.Mega
                && ids.Contains(x.id) && x.readed);
            var images = (await db.Works.Include(x => x.workGroup).ThenInclude(x => x.user)
                .Where(x => x.service == service && x.workGroup.parentId == postId).ToListAsync())
                .Where(x => ids.Any(id => x.urlPath.StartsWith($"Mega/{id}/", StringComparison.Ordinal))).ToList();
            var missing = images.Count(x => !File.Exists(Path.Combine(download_dir_tmp, x.TmpSubPath)));
            Log($"KeyZipMega test result: {completed}/{works.Count} archives completed, {images.Count} image records, {missing} missing files, {keys.Count} tasks remaining.");
            return keys.Count == 0 && completed == works.Count && images.Count > 0 && missing == 0;
        }
#endif
        private async Task ParseKeyZipMega(WorkGroup workGroup, List<JToken> attachments)
        {
            var keyFiles = attachments
                .Where(x => !IsDeferredAttachment(x))
                .Where(x => String.Equals(Path.GetFileName(x.Value<string>("name")), "key.zip", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (keyFiles.Count == 0)
                return;
            if (keyFiles.Count != 1 || String.IsNullOrWhiteSpace(keyFiles[0].Value<string>("path")))
            {
                LogError($"Invalid KeyZipMega {workGroup.service}/{workGroup.id}");
                return;
            }

            var keyWork = new Work
            {
                service = workGroup.service,
                urlPath = keyFiles[0].Value<string>("path"),
                name = keyFiles[0].Value<string>("name")
            };
            var (success, entries) = await httpArchiveEntriesReader.GetEntries(keyWork.DownloadURL);
            if (!success)
            {
                LogError($"KeyZipMega directory read failed: {workGroup.service}/{workGroup.id}");
                return;
            }
            var files = entries.Where(x => !x.IsDirectory && !String.IsNullOrWhiteSpace(x.FullName)
                && !x.FullName.Contains('/') && !x.FullName.Contains('\\')
                && x.FullName.IsImage()
                && Regex.IsMatch(Path.GetFileNameWithoutExtension(x.FullName), "^[A-Za-z0-9_-]{8}#[A-Za-z0-9_-]{43}$")).ToList();
            if (files.Count != 1)
            {
                LogError($"Invalid KeyZipMega {workGroup.service}/{workGroup.id}: expected one MEGA entry, found {files.Count} in {entries.Count} archive entries");
                return;
            }
            var token = Path.GetFileNameWithoutExtension(files[0].FullName);
            var megaUri = new Uri("https://mega.nz/file/" + token);
            INode node;
            try
            {
                node = await mega.GetNodeFromLinkAsync(megaUri);
            }
            catch (ApiException e) when (
                e.ApiResultCode == ApiResultCode.ResourceNotExists ||
                e.ApiResultCode == ApiResultCode.ResourceExpired ||
                e.ApiResultCode == ApiResultCode.AccessDenied ||
                e.ApiResultCode == ApiResultCode.CryptographicError ||
                e.ApiResultCode == ApiResultCode.ResourceAdministrativelyBlocked ||
                e.ApiResultCode == ApiResultCode.BadArguments)
            {
                LogError($"Invalid KeyZipMega {workGroup.service}/{workGroup.id}");
                return;
            }
            var name = node is null ? null : Path.GetFileName(node.Name);
            if (node is null || node.Type != NodeType.File || node.Size <= 0 || node.Size > ArchiveExtractor.MaxArchiveBytes ||
                Path.GetExtension(name).ToLowerInvariant() is not (".zip" or ".rar" or ".7z"))
            {
                LogError($"Invalid KeyZipMega {workGroup.service}/{workGroup.id}");
                return;
            }
            if (database.ExternalWorks.Count(x => x.id == node.Id && x.type == ExternalWork.ExternalWorkType.Mega) > 0)
                return;
            var index = (database.ExternalWorks.Where(x => (x.workGroup.id == workGroup.id || x.workGroup.parentId == workGroup.id)
                && x.workGroup.user.service == workGroup.service)
                .Max(x => (int?)x.index) ?? 0) + 1;
            database.ExternalWorks.Add(new ExternalWork
            {
                id = node.Id,
                type = ExternalWork.ExternalWorkType.Mega,
                name = name,
                url = megaUri.AbsoluteUri,
                index = index,
                workGroup = workGroup
            });
            await database.SaveChangesAsync();
            Log($"Parse KeyZipMega: {workGroup.service}/{workGroup.id} => {name} ({node.Size} bytes)");
        }
        private async Task<bool> PostProcessZip(PawchiveBaseWork work, string archivePath)
        {
            var attachment = work as Work;
            var external = work as ExternalWork;
            var group = attachment?.GetGroup ?? external.workGroup;
            var parent = group.ParentGroup;
            bool googleDriveImageZip = external != null && group.user.dowloadExternalWorks == User.DownloadExternalWorkType.GoogleDriveImageZip;
            bool mediaZip = external?.type == ExternalWork.ExternalWorkType.GoogleDrive
                && group.user.dowloadExternalWorks == User.DownloadExternalWorkType.GoogleDriveMediaZip;
            bool megaImageZip = external?.type == ExternalWork.ExternalWorkType.Mega && group.user.dowloadExternalWorks == User.DownloadExternalWorkType.MegaImages;
            bool createImageGroup = attachment != null || googleDriveImageZip || mediaZip || megaImageZip
                || group.user.dowloadExternalWorks == User.DownloadExternalWorkType.KeyZipMega;
            var destinationDirectory = Path.Combine(Path.GetDirectoryName(archivePath),
                Path.GetFileNameWithoutExtension(archivePath) + "_images");
            string archiveId = null;
            string imageKeyPrefix = null;
            if (createImageGroup)
            {
                destinationDirectory = Path.GetDirectoryName(archivePath);
                archiveId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    Encoding.UTF8.GetBytes(attachment != null
                        ? $"Attachment/{attachment.service}/{attachment.urlPath}" : $"{external.type}/{external.id}")));
                // 外链沿用原标识；附件路径可能很长，使用固定长度的来源标识。
                imageKeyPrefix = attachment != null ? $"Attachment/{archiveId}" : $"{external.type}/{external.id}";
            }
            var (success, files) = await ArchiveExtractor.ExtractFiles(archivePath, destinationDirectory,
                mediaZip ? PostDownloadPolicy.IsMediaFile : PostDownloadPolicy.IsImageFile,
                flatFileName: archiveId, requireImagesOnly: attachment != null || googleDriveImageZip || megaImageZip,
                excludeFile: mediaZip ? path => path.Split('/', '\\').SkipLast(1).Contains("progress", StringComparer.OrdinalIgnoreCase) : null);
            if (!success)
                return false;
            int videoCount = 0;
            if (createImageGroup)
            {
                try
                {
                    if (mediaZip)
                        foreach (var file in files.Where(x => Path.GetExtension(x.path).IsVideo()))
                        {
                            var target = Path.Combine(download_dir_tmp, external.TmpVideoSubPath + Path.GetFileName(file.path));
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            File.Move(file.path, target, true);
                            videoCount++;
                        }
                    File.Delete(archivePath);
                }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    LogError($"Archive cleanup failed {GetDownloadQueueKey(work)}: {e.Message}");
                    return false;
                }
                // 先按全包分配页号，与平铺文件名及图片唯一键保持一致。
                var directories = files.Select((file, i) => (file, index: i + 1))
                    .Where(x => !mediaZip || x.file.path.IsImage())
                    .GroupBy(x => x.file.directory, StringComparer.OrdinalIgnoreCase);
                foreach (var directory in directories)
                {
                    var imageGroup = new WorkGroup
                    {
                        id = await database.GetNextChildId(),
                        parent = parent,
                        parentId = parent.id,
                        PublishedAt = parent.PublishedAt,
                        user = parent.user,
                        title = $"{parent.title} [{Path.GetFileNameWithoutExtension(attachment?.name ?? external.name)}]",
                        fetched = true,
                        downloadStatus = DownloadStatus.Downloading
                    };
                    foreach (var (file, index) in directory)
                        imageGroup.works.Add(new Work
                        {
                            service = group.service,
                            urlPath = $"{imageKeyPrefix}/{index}",
                            name = archiveId + Path.GetExtension(file.path),
                            index = index,
                            workGroup = imageGroup
                        });
                    database.WorkGroups.Add(imageGroup);
                }
                // 调用方将图片组、图片和压缩包下载完成标记在同一次SaveChanges中提交。
            }
            Log($"Extract archive: {group.service}/{parent.id} {files.Count - videoCount} images");
            return true;
        }
        public override bool ListenerUtil_IsValidUrl(string url)
        {
            if (url.StartsWith(baseUrl))
                return true;
            return false;
        }
        static public void CheckStatusCode(HttpResponseMessage response)
        {
            if (!response.IsSuccessStatusCode)
                throw new Exception("HTTP Not Success");
        }

        private static string GetDownloadQueueKey(PawchiveBaseWork work)
        {
            return work switch
            {
                Work w => $"Work|{w.service}|{w.urlPath}",
                ExternalWork w => $"ExternalWork|{(int)w.type}|{w.id}",
                _ => throw new ArgumentException($"Unsupported Pawchive work type: {work.GetType().FullName}")
            };
        }

        private async Task<PawchiveBaseWork> LoadDownloadQueueWork(string key)
        {
            var parts = key.Split(new[] { '|' }, 3);
            if (parts.Length != 3)
                return null;
            if (parts[0] == "Work")
                return await database.Works
                    .Include(x => x.workGroup)
                    .ThenInclude(x => x.user)
                    .FirstOrDefaultAsync(x => x.service == parts[1] && x.urlPath == parts[2]);
            if (parts[0] == "ExternalWork" && int.TryParse(parts[1], out var type))
            {
                var externalWorkType = (ExternalWork.ExternalWorkType)type;
                return await database.ExternalWorks
                    .Include(x => x.workGroup)
                    .ThenInclude(x => x.user)
                    .FirstOrDefaultAsync(x => x.type == externalWorkType && x.id == parts[2]);
            }
            return null;
        }

        // 下载(加入队列)应当下载的图片，将收藏的作品加入fav文件夹，从fav中删除多余的文件,从tmp中删除已读
        // 只管理图片，对dettach类型(视频等)只负责加到下载队列
        private void SyncLocalFile(bool weeklyTask)
        {
            // 查找tmp目录，将所有应下载的文件加入队列
            {
                var illustGroups = (from illustGroup in database.WorkGroups
                                    where illustGroup.downloadStatus == DownloadStatus.Downloading
                                           && illustGroup.fetched == true
                                           && (illustGroup.fav || !illustGroup.readed)
                                           && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                    select illustGroup).ToList();
                var tmp = downloadQueue.Count;
                foreach (var workGroup in illustGroups)
                {
                    bool localImages = workGroup.IsChild && !workGroup.isNonImage;
                    var works = workGroup.GetShouldDownloadWorks().ToList();
                    // 子组的下载完成状态独立于父组的图片阅读状态。
                    if (workGroup.isNonImage && works.Count > 0 && works.All(work => work.DettachDownloaded))
                    {
                        workGroup.DettachDownloaded = true;
                        workGroup.downloadStatus = DownloadStatus.Downloaded;
                        continue;
                    }
                    bool complete = true;
                    foreach (var work in works)
                    {
                        if (work.Dettached && work.DettachDownloaded)
                            continue;
                        var path = Path.Combine(download_dir_tmp, work is Work attachment ? attachment.DownloadSubPath : work.TmpSubPath);
                        if (!work.Dettached && (work is Work preview && preview.DownloadPreview
                            ? preview.GetLocalPath(download_dir_tmp) != "" : File.Exists(path)))
                            continue;
                        complete = false;
                        // 解压图片没有远端下载地址，仍不单独入队。
                        if (!localImages)
                        {
                            var key = GetDownloadQueueKey(work);
                            if (!downloadQueue.Contains(key))
                                downloadQueue.Add(key);
                        }
                    }
                    if (complete)
                        workGroup.downloadStatus = DownloadStatus.Downloaded;
                }
                PendingDownloadCount = downloadQueue.Count;
                if (downloadQueue.Count > tmp)
                    Log($"Update Download Queue {tmp}=>{downloadQueue.Count}");
            }
            database.SaveChanges();
            //整理Fav文件夹
            if (weeklyTask)
            {
                var favoriteDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(download_dir_fav) };
                foreach (var user in database.Users.Where(x => x.AuthorStorageName != null).ToList())
                    favoriteDirectories.Add(Path.Combine(download_dir_unified_fav, user.AuthorStorageName, "pawchive"));
                var existedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in favoriteDirectories)
                    if (Directory.Exists(dir))
                        existedFiles.UnionWith(Directory.GetFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true }));
                var illustGroups = (from illustGroup in database.WorkGroups.Include(x => x.externalWorks)
                                    where illustGroup.fav && !illustGroup.isNonImage
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                    foreach (var illust in illustGroup.GetImagePages())
                        if (!illust.excluded)
                        {
                            var favDirectory = illustGroup.user.AuthorStorageName == null ? download_dir_fav : download_dir_unified_fav;
                            var tmp_path = illust.GetLocalPath(download_dir_tmp);
                            var fav_path = Path.GetFullPath(Path.Combine(favDirectory, illust.FavSubPath));
                            var preview_path = illust is Work ? Work.GetPreviewPath(fav_path) : null;
                            if (preview_path != null && !existedFiles.Contains(fav_path)
                                && tmp_path == Path.Combine(download_dir_tmp, Work.GetPreviewPath(illust.TmpSubPath)))
                                fav_path = preview_path;
                            if (!existedFiles.Remove(fav_path) && CopyFile(tmp_path, fav_path) == 0 && preview_path != null)
                                existedFiles.Remove(preview_path);//原图未就绪或复制失败时保留已有预览图
                        }
                foreach (var file in existedFiles)//剩下的都是不需要的文件
                    DeleteFile(file);
                foreach (var dir in favoriteDirectories)
                    if (Directory.Exists(dir))
                        Util.ClearEmptyFolders(dir);
            }
            //清理tmp文件夹
            {
                int ct = 0;
                var queuedWorks = downloadQueue.ToHashSet();
                var workGroups = (from illustGroup in database.WorkGroups
                                    where illustGroup.readed && illustGroup.fetched && !illustGroup.fav && !illustGroup.isNonImage
                                        && illustGroup.downloadStatus != DownloadStatus.Deleted
                                    select illustGroup).ToList();
                foreach (var workGroup in workGroups)
                {
                    var works = workGroup.works.Where(work => !work.Dettached).ToList();
                    if (works.Any(work => queuedWorks.Contains(GetDownloadQueueKey(work))))
                        continue;
                    bool complete = true;
                    foreach (var work in works)
                    {
                        var originalPath = Path.Combine(download_dir_tmp, work.TmpSubPath);
                        foreach (var path in new[] { originalPath, Work.GetPreviewPath(originalPath) })
                            if (File.Exists(path))
                            {
                                int deleted = DeleteFile(path);
                                ct += deleted;
                                complete &= deleted != 0;
                            }
                    }
                    if (complete)
                        workGroup.downloadStatus = DownloadStatus.Deleted;
                }
                database.SaveChanges();
                if (ct > 0)
                    Log($"Delete from tmp:{ct}");
                if (weeklyTask)
                    Util.ClearEmptyFolders(download_dir_tmp, DateTime.UtcNow.AddMonths(-1));
            }
        }
#pragma warning disable CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        public async override Task<List<ExplorerQueue>> GetExplorerQueues()
        {
            var ret = new List<ExplorerQueue>();
            ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.Fav, "0", "Fav"));
            ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.Main, "0", "Main"));
            using var db = NewDbContext(true);
            foreach (var user in db.Users.AsNoTracking().Where(x => x.followStatus == UserFollowQueueStatus.Queued).ToList())
                ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.User, $"{user.service}/{user.id}", user.displayId));
            return ret;
        }
#pragma warning restore CS1998
#pragma warning disable CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        public async override Task<List<ExplorerFileBase>> GetExplorerQueueItems(ExplorerQueue queue)
#pragma warning restore CS1998
        {
            var result = new List<ExplorerFileBase>();
            using var db = NewDbContext(true);
            if (queue.type == ExplorerQueue.QueueType.Main)
            {
                var illustGroups = (from illustGroup in db.WorkGroups.AsNoTracking()
                                        .Include(x => x.user)
                                        .Include(x => x.works)
                                        .Include(x => x.externalWorks)
                                    where (illustGroup.fetched || illustGroup.downloadStatus == DownloadStatus.Pending)
                                       && illustGroup.readed == false && illustGroup.fav == false
                                       && !illustGroup.isNonImage
                                       && illustGroup.user.followStatus == UserFollowQueueStatus.Followed
                                       && (illustGroup.downloadStatus == DownloadStatus.Pending
                                           || illustGroup.downloadStatus == DownloadStatus.Downloading
                                           || illustGroup.downloadStatus == DownloadStatus.Downloaded)
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    if (illustGroup.IsChild && !illustGroup.works.Any(x => x.urlPath.StartsWith("Attachment/", StringComparison.Ordinal))
                        && !illustGroup.user.DownloadsExternalArchiveImages)
                        continue;
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    if(exploreFile.validPageCount()>0)
                        result.Add(exploreFile);
                }
            }
            else if (queue.type == ExplorerQueue.QueueType.Fav)
            {
                var illustGroups = (from illustGroup in db.WorkGroups.AsNoTracking()
                                        .Include(x => x.user)
                                        .Include(x => x.works)
                                        .Include(x => x.externalWorks)
                                    where illustGroup.fetched && illustGroup.fav && !illustGroup.isNonImage
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    if (exploreFile.validPageCount() > 0)
                        result.Add(exploreFile);
                }
            }
            else
            {
                string id_text = queue.id;
                string service = id_text.Substring(0, id_text.IndexOf('/'));
                string id = id_text.Substring(id_text.IndexOf('/') + 1);
                var illustGroups = (from illustGroup in db.WorkGroups.AsNoTracking()
                                        .Include(x => x.user)
                                        .Include(x => x.works)
                                        .Include(x => x.externalWorks)
                                    where (illustGroup.fetched || illustGroup.downloadStatus == DownloadStatus.Pending)
                                       && (!illustGroup.readed || illustGroup.fav)
                                       && !illustGroup.isNonImage
                                       && illustGroup.user.id == id && illustGroup.user.service == service
                                       && (illustGroup.fav || illustGroup.downloadStatus == DownloadStatus.Pending
                                           || illustGroup.downloadStatus == DownloadStatus.Downloading
                                           || illustGroup.downloadStatus == DownloadStatus.Downloaded)
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    if (!illustGroup.fav && illustGroup.IsChild && !illustGroup.works.Any(x => x.urlPath.StartsWith("Attachment/", StringComparison.Ordinal))
                        && !illustGroup.user.DownloadsExternalArchiveImages)
                        continue;
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    if (exploreFile.validPageCount() > 0)
                        result.Add(exploreFile);
                }
            }
            if (queue.type == ExplorerQueue.QueueType.User)
                result = result.OrderByDescending(x => long.Parse(((ExplorerFile)x).illustGroup.parentId ?? x.id))
                    .ThenBy(x => ((ExplorerFile)x).illustGroup.IsChild)
                    .ThenByDescending(x => long.Parse(x.id)).ToList();
            else if (queue.type == ExplorerQueue.QueueType.Fav)
                result = result.OrderBy(x => ((ExplorerFile)x).illustGroup.user.displayText)
                    .ThenBy(x => long.Parse(x.id)).ToList();
            else
                result.Sort((l, r) => (l as ExplorerFile).illustGroup.title.CompareTo((r as ExplorerFile).illustGroup.title));
            return result;
        }

        private async Task<(string id, string service)> FetchWorkGroupDetails((string id, string service) lastGroup)
        {
            // 从上批末尾继续，避免失败的帖子占满下一批。
            foreach (var illustGroup in (from illustGroup in database.WorkGroups
                                         where illustGroup.fetched == false && illustGroup.parentId == null
                                            && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                         orderby string.Compare(illustGroup.id, lastGroup.id) < 0
                                            || (illustGroup.id == lastGroup.id && string.Compare(illustGroup.user.service, lastGroup.service) <= 0),
                                            illustGroup.id, illustGroup.user.service
                                         select illustGroup).Take(30).ToList())
            {
                lastGroup = (illustGroup.id, illustGroup.user.service);
                await FetchWorkGroupDetail(illustGroup);
            }
            Log("Fetch Groups Done");
            return lastGroup;
        }

        //获取作品列表
        private async Task FetchWorkGroupListByUsers()
        {
            //注意linq语句产生的Iqueryable不是立即返回，而是一直占用连接,此期间无法进行其它查询
            //加上ToList令查询完成后再执行循环
            //获取follow/queue作者的作品
            var fetchedUsers = new List<User>();
            foreach (var user in (from user in database.Users
                                  where user.followStatus != UserFollowQueueStatus.None
                                  select user).ToList())
                if (await FetchWorkGroupListByUser(user))
                    fetchedUsers.Add(user);
            Log("Fetch User Done");
            foreach (var user in fetchedUsers)
            {
                // 列表完整且详情齐备后一次性判断；中断或详情失败的组继续保留 Pending。
                var pendingGroups = (await database.WorkGroups.Where(x => x.fetched
                    && x.user.id == user.id && x.user.service == user.service && x.downloadStatus == DownloadStatus.Pending)
                    .ToListAsync()).ToLookup(x => x.parentId ?? x.id);
                if (pendingGroups.Count > 0)
                {
                    var posts = await database.WorkGroups.Where(x => x.parentId == null
                        && x.user.id == user.id && x.user.service == user.service)
                        .Select(x => new { x.id, x.title, x.PublishedAt }).ToListAsync();
                    foreach (var post in PostDownloadPolicy.SelectPosts(posts.Select(x => (x.id, x.title, x.PublishedAt)),
                        user.postVersionRule, pendingGroups.Select(x => x.Key).ToHashSet()))
                        foreach (var group in pendingGroups[post.Id])
                        {
                            if ((!post.PassesVersionFilter || group.IsWip) && !group.fav)
                                group.downloadStatus = DownloadStatus.Skip;
                            else if (!(group.IsChild && !group.isNonImage)
                                && group.works.Count == 0 && group.externalWorks.All(x => x.IsMegaFolderReference) && group.children.Count == 0)
                            {
                                group.readed = true;
                                group.downloadStatus = DownloadStatus.Skip;
                            }
                            else
                            {
                                if (user.downloadAttachmentArchiveImages)
                                {
                                    if (user.postVersionRule == PostVersionRule.ArchiveLanguageSuffix)
                                        foreach (var work in PostDownloadPolicy.GetSkippedLanguageArchives(group.works))
                                            work.excluded = true;
                                    var archives = group.works.Where(x => !x.excluded && !x.DettachDownloaded && x.Ext.IsZip()
                                        && !File.Exists(Path.Combine(download_dir_tmp, x.DownloadSubPath))).ToList();
                                    if (archives.Count > 0 && !await CheckAttachmentArchives(group, archives))
                                        continue; // 保留 Pending，下次再检查。
                                }
                                group.downloadStatus = group.GetShouldDownloadWorks().Any()
                                    ? DownloadStatus.Downloading : DownloadStatus.Skip;
                            }
                        }
                }
                await database.SaveChangesAsync();
            }
        }
        public async Task AddQueuedUser(string id, string service)
        {
            using (var db = NewDbContext(true))
            {
                var user = db.Users.AsNoTracking().Where(x => x.id == id && x.service == service).FirstOrDefault();
                if (user is not null && user.followStatus != UserFollowQueueStatus.None)
                    return;
            }
            await QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetUserFollowOrQueue,
                TargetKey = $"{service}/{id}",
                Value = (int)UserFollowQueueStatus.Queued
            });
        }
        private async Task RunSchedule(bool enableScheduleTasks)
        {
            //和pixiv不同，请求次数很少，除了下载图片不需要使用队列
            //由于hitomi不提供浏览收藏等数据，通过tag或搜索获得的作品良莠不齐，因此只做关注作者相关功能，不做随机浏览队列
            int last_daily_task = DateTime.Now.Day;
            var nextGroupFetch = DateTime.Now.AddHours(2);
            var lastGroup = (id: string.Empty, service: string.Empty);
            await ApplyPendingUiOperations();
            if (enableScheduleTasks)
                SyncLocalFile(weeklyTask: false);
            await RunPendingAndScheduleLoop(
                ApplyPendingUiOperations,
                async () =>
                {
                    //await ReloadDb();
                    if (DateTime.Now.Day != last_daily_task)//每日一次
                    {
                        last_daily_task = DateTime.Now.Day;
                        await FetchWorkGroupListByUsers();
                        await ApplyPendingUiOperations();
                        bool weeklyTask = DateTime.Now.DayOfWeek == DayOfWeek.Monday;
                        if (weeklyTask)
                        {
                            foreach (var user in database.Users.ToList())//更新作者
                                await FetchUser(user.id, user.service);
                        }
                        SyncLocalFile(weeklyTask);
                    }
                    if (DateTime.Now >= nextGroupFetch)
                    {
                        nextGroupFetch = DateTime.Now.AddHours(2);
                        lastGroup = await FetchWorkGroupDetails(lastGroup);
                    }
                    //同时下载太多503
                    await ProcessIllustDownloadQueue(downloadQueue, 40);
                    PendingDownloadCount = downloadQueue.Count;
                },
                new TimeSpan(0, 30, 0),
                enableScheduleTasks);
        }
        public override async Task<bool> ListenerUtil_FollowUser(string url)
        {
            var regex = new Regex(baseUrl + "/([a-z]+)/user/([^/]+)(/.*)?$");
            var results = regex.Match(url).Groups;
            if (results.Count > 1)
            {
                var service = results[1].Value;
                var id = results[2].Value;
                await AddQueuedUser(id, service);
                return true;
            }
            return false;
        }

        private async Task ResetFailedImageGroups(List<Work> failedWorks, List<string> workList)
        {
            foreach (var failedGroup in failedWorks.GroupBy(x => x.GetGroup))
            {
                var group = failedGroup.Key;
                var groupKey = $"{group.service}/{group.id}";
                try
                {
                    bool notFound = false;
                    foreach (var work in failedGroup)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2));
                        using var request = new HttpRequestMessage(HttpMethod.Head, work.DownloadURL);
                        request.Headers.UserAgent.ParseAdd("aria2/1.33.0");
                        request.Headers.Accept.ParseAdd("*/*");
                        request.Headers.Referrer = new Uri(baseUrl);
                        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                        if (response.StatusCode == HttpStatusCode.NotFound)
                        {
                            notFound = true;
                            break;
                        }
                        if (response.StatusCode == HttpStatusCode.TooManyRequests)
                            break;
                    }
                    if (notFound)
                    {
                        if (group.fav)
                        {
                            LogError($"Image URL returned 404 in favorite group: {groupKey}");
                            continue;
                        }
                        // 父组目录也存放子组解压的图片，只删除本组登记的图片及其临时文件。
                        var root = Path.GetFullPath(download_dir_tmp).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                        var paths = group.works.Where(x => x.Ext.IsImageExt())
                            .SelectMany(x => new[] { Path.Combine(download_dir_tmp, x.TmpSubPath), Path.Combine(download_dir_tmp, Work.GetPreviewPath(x.TmpSubPath)) })
                            .SelectMany(x => new[] { x, x + ".aria2", x + ".part", x + ".part.aria2" })
                            .Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        if (paths.Any(x => !x.StartsWith(root, StringComparison.OrdinalIgnoreCase)))
                        {
                            LogError($"Can't reset group outside download directory: {groupKey}");
                            continue;
                        }
                        foreach (var path in paths)
                            DeleteFile(path);
                        group.fetched = false;
                        await database.SaveChangesAsync();
                        var keys = group.works.Select(GetDownloadQueueKey).Concat(group.externalWorks.Select(GetDownloadQueueKey)).ToHashSet();
                        workList.RemoveAll(keys.Contains);
                        Log($"Image URL returned 404: {groupKey}, queued for scheduled fetch");
                        continue;
                    }
                }
                catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException)
                {
                    Log($"Can't check image URLs {groupKey}: {e.Message}");
                }
                foreach (var work in failedGroup)
                {
                    var key = GetDownloadQueueKey(work);
                    workList.Remove(key);
                    workList.Add(key);
                }
            }
        }

        private async Task<bool> CheckAttachmentArchives(WorkGroup group, List<Work> archives)
        {
            var postUrl = $"{baseUrl}/{group.service}/user/{group.user.id}/post/{group.parentId ?? group.id}";
            HashSet<string> missing;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, postUrl);
                request.Headers.Accept.ParseAdd(System.Net.Mime.MediaTypeNames.Text.Html);
                using var response = await httpClient.SendAsync(request);
                response.EnsureSuccessStatusCode();
                var doc = new HtmlDocument();
                doc.LoadHtml(await response.Content.ReadAsStringAsync());
                // 正常链接用 download 属性，缺失附件用显示名。同名时无法确定缺的是哪一个。
                const string missingClass = "post__attachment-link--missing";
                missing = doc.DocumentNode.Descendants()
                    .Where(x => x.HasClass("post__attachment-link") || x.HasClass(missingClass))
                    .GroupBy(x => HtmlEntity.DeEntitize(x.GetAttributeValue("download", x.InnerText).Trim()))
                    .Where(g => g.Count() == 1 && g.First().HasClass(missingClass))
                    .Select(g => g.Key).ToHashSet();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                Log($"Can't check missing attachments {postUrl}: {e.Message}");
                return false;
            }

            bool success = true;
            foreach (var archive in archives)
            {
                if (missing.Contains(archive.name) && group.works.Count(x => x.name == archive.name) == 1)
                {
                    archive.excluded = true;
                    continue;
                }
                var check = await PostDownloadPolicy.CheckImageArchive(archive.name, archive.urlPath, httpArchiveEntriesReader.GetEntries);
                if (!check.success)
                    success = false;
                else if (!check.isImageArchive)
                    archive.excluded = true;
            }
            return success;
        }

        private async Task ProcessIllustDownloadQueue(List<string> workList, int limit = -1)
        {
            try
            {
                var download_illusts = new List<(string key, PawchiveBaseWork work)>();
                var ignore_illusts = new List<string>();
                int download_ct = 0;
                foreach (var key in workList.ToList())
                {
                    var work = await LoadDownloadQueueWork(key);
                    if (work is null || (work is Work queuedWork && !queuedWork.GetGroup.fetched))
                    {
                        ignore_illusts.Add(key);
                        continue;
                    }
                    var group = work is Work imageWork ? imageWork.GetGroup : ((ExternalWork)work).workGroup;
                    // 下载预览图时，此处后缀名可能不正确，队列里通过解析文件头确定正确格式。
                    var path = Path.Combine(download_dir_tmp, work is Work attachment ? attachment.DownloadSubPath : work.TmpSubPath);
                    var dir = Path.GetDirectoryName(path).Replace('\\','/');
                    var filename = Path.GetFileName(path);
                    var ext = work.Ext;
                    if ((ext.IsImageExt() || ext.IsVideo()) && work is Work)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2));
                        Util.TouchDir(dir);
                        if (await downloader.Add(Downloader.DownloaderType.Aria2DownloadQueue, work.DownloadURL, dir, filename) == DownloadAddResult.TryLater)
                            continue;
                    }
                    else if (work is ExternalWork { IsMegaImage: true } image)
                    {
                        if (await downloader.Add(image, download_dir_tmp) == DownloadAddResult.TryLater)
                            continue;
                    }
                    else if ((ext.IsVideo() || ext.IsZip()) && work is ExternalWork)
                    {
                        var mode = group.user.dowloadExternalWorks;
                        if (mode is User.DownloadExternalWorkType.GoogleDriveImageZip or User.DownloadExternalWorkType.GoogleDriveMediaZip)
                        {
                            if (((ExternalWork)work).type != ExternalWork.ExternalWorkType.GoogleDrive || !ext.IsZip())
                            {
                                ignore_illusts.Add(key);
                                continue;
                            }
                            if (!File.Exists(path))
                                await googleDriveDownloader.Add(work.DownloadURL, dir, filename, PostDownloadPolicy.GetGoogleDriveZipFilter(mode));
                        }
                        else if (!File.Exists(path))
                            if (await downloader.Add(work, download_dir_tmp) == DownloadAddResult.TryLater)
                                continue;
                    }
                    else if (ext.IsZip() && work is Work)
                    {
                        if (!File.Exists(path))
                        {
                            await Task.Delay(TimeSpan.FromSeconds(2));
                            if (await downloader.Add(Downloader.DownloaderType.Aria2DownloadQueue, work.DownloadURL, dir, filename) == DownloadAddResult.TryLater)
                                continue;
                        }
                    }
                    else
                    {
                        ignore_illusts.Add(key);
                        continue;
                    }
                    download_ct++;
                    download_illusts.Add((key, work));
                    if (limit >= 0 && download_ct >= limit)
                        break;
                }
                foreach (var key in ignore_illusts)
                    workList.Remove(key);
                ignore_illusts.Clear();

                //等待完成并查询状态
                await downloader.WaitForAll();
                //检查结果，以本地文件为准，无视aria2和函数的返回
                {
                    int success_ct = 0;
                    var failedImages = new List<Work>();
                    //var fail_illustGroup=new HashSet<WorkGroup>();
                    foreach (var (key, illust) in download_illusts)
                    {
                        var path = Path.Combine(download_dir_tmp, illust is Work attachment ? attachment.DownloadSubPath : illust.TmpSubPath);
                        var localComplete = File.Exists(path);
                        if (localComplete && illust.Ext.IsZip())
                            localComplete = await PostProcessZip(illust, path);
                        if (!localComplete)
                        {
//                            Log($"Download Fail: {illust.url}");
                            if (illust is Work failed && failed.Ext.IsImageExt() && !failed.GetGroup.IsChild)
                                failedImages.Add(failed);
                            else
                            {
                                workList.Remove(key);//移到队末
                                workList.Add(key);
                            }
                            //fail_illustGroup.Add(illust.workGroup);
                            //throw new Exception("debug");
                        }
                        else
                        {
                            success_ct++;
                            workList.Remove(key);
                            if (illust.Dettached) // dettach类型只下载一次，
                                illust.DettachDownloaded = true;
                            //转换格式
                        }
                    }
                    await database.SaveChangesAsync();
                    await ResetFailedImageGroups(failedImages, workList);
                    Log($"Process Download Queue: {success_ct}/{download_illusts.Count} Success, {downloadQueue.Count} Left.");
                }
            }
            catch (Exception e)
            {
                // 丢弃本批未保存的状态，避免后续任务误提交；下次启动重新扫描未完成任务。
                database.ChangeTracker.Clear();
                LogError($"Download batch interrupted: {e}");
            }
        }

    }
}
