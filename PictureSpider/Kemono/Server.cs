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

namespace PictureSpider.Kemono
{
    public partial class Server : BaseServerWithBackgroundDB<Database>, IDisposable
    {
        private HttpClient httpClient;
        //api/v1/fanbox/user/7349257/posts-legacy
        public static string baseUrl = "https://kemono.cr";
        public static string baseHost = "kemono.cr";
        private string baseAPIUrl = "https://kemono.cr/api/v1";

        private string download_dir_root = "";
        private string download_dir_tmp = "";
        private string download_dir_fav = "";
        Downloader downloader;
        CookieContainer cookies = new CookieContainer();
        MegaApiClient mega;//从downloader借的mega client，用于访问
        GoogleDriveDownloadQueue googleDriveDownloader;
        private List<string> downloadQueue = new List<string>();//计划下载的work key,线程不安全,只在RunSchedule里使用
        public Server(Config config):base(config, config.KemonoConnectStr)
        {
            logPrefix = "K";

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
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/145.0.0.0 Safari/537.36");
            httpClient.DefaultRequestHeaders.Add("Connection", "keep-alive");
            httpClient.DefaultRequestHeaders.Referrer=new Uri($"{baseUrl}/fanbox/user/7349257");

            download_dir_root = config.KemonoDownloadDir;
            download_dir_fav = Path.Combine(download_dir_unified_fav, "Kemono");
            download_dir_tmp = download_dir_root;
            var megaDownloader = new MegaDownloadQueue(config.Proxy, config.Proxy);
            mega = megaDownloader.MegaClient;
            googleDriveDownloader = new GoogleDriveDownloadQueue(config.ProxyGo, config.GoogleDriveApiKey);
            downloader = new Downloader(new Aria2DownloadQueue(Downloader.DownloaderPostfix.Kemono, config.ProxyGo, baseUrl),megaDownloader,googleDriveDownloader);

            Util.TouchDir(download_dir_root, download_dir_tmp, download_dir_fav);
        }
        public void Dispose()
        {
            httpClient.Dispose();
            googleDriveDownloader.Dispose();
        }
        public override Task Init()
        {
#if DEBUG
            _ = Task.Run(() => RunSchedule(false));
#else
            LogError("Kemono原图服务器似乎有问题，暂停抓取和下载，只执行本地同步及UI待处理数据库操作");
            _ = Task.Run(() => RunSchedule(true));
#endif
            return Task.CompletedTask;
        }
        private async Task ParseGroupContent(WorkGroup workGroup)
        {
            var doc = new HtmlDocument();
            doc.LoadHtml(workGroup.desc ?? "");
            // 补录另一下载源时保留旧编号，避免同名文件覆盖已有外链文件。
            var index = (database.ExternalWorks.Where(x => x.workGroup.id == workGroup.id && x.workGroup.user.service == workGroup.service)
                .Max(x => (int?)x.index) ?? 0) + 1;
            var anodes = doc.DocumentNode.SelectNodes("//a");
            if (anodes is null)
                return;
            foreach (var anode in anodes)
                if (anode.Attributes["href"] is not null)
                {
                    try
                    {
                        //包含一个mega文件夹
                        //patreon/user/3659577/post/117461502/revision/9878902
                        //<p><img src=\"/05/68/0568e59bd4bfdea28e3b3183046b81668dc841dfd5bcdc847612248a161138f2.webp\"></p><p>Hi guys!</p><p><a href=\"https://mega.nz/folder/CRR1FKwK#TvDSfT70WLo16AppXzIBtQ\" rel=\"noopener noreferrer\">DOWNLOAD</a>&nbsp;(Watermark-free)</p>
                        if (anode.Attributes["href"].Value.StartsWith("https://mega.nz/folder/"))//Mega folder
                        {
                            var rootUri = new Uri(anode.Attributes["href"].Value);
                            foreach (var meganode in await mega.GetNodesFromLinkAsync(rootUri))//GetNodesFromLinkAsync是递归的
                                if (meganode.Type == NodeType.File)
                                {
                                    var ext = Path.GetExtension(meganode.Name);
                                    if (ext.IsVideo())//暂时只处理video
                                    {
                                        var work = new ExternalWork
                                        {
                                            url = GetMegaLink(meganode, rootUri).AbsoluteUri,
                                            id = meganode.Id,
                                            type = ExternalWork.ExternalWorkType.Mega,
                                            name = meganode.Name,
                                            index = index++
                                        };
                                        if (database.ExternalWorks.Count(x => x.id == work.id && x.type == work.type) > 0)
                                            continue;
                                        work.workGroup = workGroup;
                                        database.ExternalWorks.Add(work);
                                        await database.SaveChangesAsync();
                                    }
                                }
                        }
                        else if (anode.Attributes["href"].Value.StartsWith("https://drive.google.com/"))
                        {
                            var url = HtmlEntity.DeEntitize(anode.Attributes["href"].Value);
                            var file = await googleDriveDownloader.GetFileInfoAsync(url);
                            if (Path.GetExtension(file.name).ToLowerInvariant().IsVideo())
                            {
                                var work = new ExternalWork
                                {
                                    url = url,
                                    id = file.id,
                                    type = ExternalWork.ExternalWorkType.GoogleDrive,
                                    name = file.name,
                                    index = index++
                                };
                                if (database.ExternalWorks.Count(x => x.id == work.id && x.type == work.type) > 0)
                                    continue;
                                work.workGroup = workGroup;
                                database.ExternalWorks.Add(work);
                                await database.SaveChangesAsync();
                            }
                        }
                        //单个mega文件 patreon/user/8693043/post/75248472
                        //<p><br></p><p>Dropbox</p><p><a href=\"https://www.dropbox.com/s/fzgnbgsrrxpohv0/55.Nilou%20%28audio%20update%29%202160p.mp4?dl=0\" rel=\"nofollow noopener\" target=\"_blank\">https://www.dropbox.com/s/fzgnbgsrrxpohv0/55.Nilou%20%28audio%20update%29%202160p.mp4?dl=0</a></p><p>MEGA</p><p><a href=\"https://mega.nz/file/YGI0jSzK#A-ZKPcngj9YkWDeo43JfK5o-rIh1Xniz0OSq08XMhU0\" rel=\"nofollow noopener\" target=\"_blank\">https://mega.nz/file/YGI0jSzK#A-ZKPcngj9YkWDeo43JfK5o-rIh1Xniz0OSq08XMhU0</a> </p>
                        else if (anode.Attributes["href"].Value.StartsWith("https://mega.nz/file/"))
                        {
                            var node = await mega.GetNodeFromLinkAsync(new Uri(anode.Attributes["href"].Value));
                            if (node is not null)
                            {
                                var ext = Path.GetExtension(node.Name);
                                if (ext.IsVideo())//暂时只处理video
                                {
                                    var work = new ExternalWork
                                    {
                                        url = anode.Attributes["href"].Value,
                                        id = node.Id,
                                        type = ExternalWork.ExternalWorkType.Mega,
                                        name = node.Name,
                                        index = index++
                                    };
                                    if (database.ExternalWorks.Count(x => x.id == work.id && x.type == work.type) > 0)
                                        continue;
                                    work.workGroup = workGroup;
                                    database.ExternalWorks.Add(work);
                                    await database.SaveChangesAsync();
                                }
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        LogError($"Fail ParseGroupContent {workGroup.id}: {e.Message}");
                        throw;
                    }
                }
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
            /*
             {{
              "id": "7349257",
              "name": "kkkkk20",
              "service": "fanbox",
              "indexed": "2021-12-09T18:24:42.391068",
              "updated": "2024-05-26T07:44:25.932852",
              "public_id": "kkkkk20",
              "relation_id": null
            }}*/
            var doc =await HttpGetJson($"{baseAPIUrl}/{service}/user/{id}/profile");
            if(doc is null||string.IsNullOrWhiteSpace(doc.Value<string>("name")))//只会fetch已关注的作者，不应出现失败
            {
                LogError($"Can't Fetch User {service}/{id}");
                return;
            }
            var user = database.Users.Where(x => x.id == id).ToList().FirstOrDefault();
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
        public async Task FetchWorkGroupListByUser(User user)
        {
            // 新用户先补全名称，避免等到每周更新，并在下载前确定作者目录。
            if (string.IsNullOrWhiteSpace(user.displayId) || user.displayId == user.id)
                await FetchUser(user.id, user.service);
            /*
             * {
                "props": {
                    "currentPage": "posts",
                    "id": "7349257",
                    "service": "fanbox",
                    "name": "kkkkk20",
                    "count": 58,
                    "limit": 50,
                    "artist": {
                        "id": "7349257",
                        "name": "kkkkk20",
                        "service": "fanbox",
                        "indexed": "2021-12-09T18:24:42.391068",
                        "updated": "2024-05-26T07:44:25.932852",
                        "public_id": "kkkkk20",
                        "relation_id": null
                    },
                    "display_data": {
                        "service": "Pixiv Fanbox",
                        "href": "https://www.pixiv.net/fanbox/creator/7349257"
                    },
                    "dm_count": 0,
                    "share_count": 0,
                    "has_links": "0"
                },
                "base": {
                    "service": "fanbox",
                    "artist_id": "7349257"
                },
                "results": [
                    {
                        "id": "7928265",
                        "user": "7349257",
                        "service": "fanbox",
                        "title": "玩弄",
                        "substring": "",
                        "published": "2024-05-15T10:03:59",
                        "file": {
                            "name": "DH057ezDhsJktxnJgm0fjQRN.jpeg",
                            "path": "/82/80/8280dffe6057e14100d2a302cbff7b76428cbc124cdafd9afc6c903c89960538.jpg"
                        },
                        "attachments": [
                            {
                                "name": "qytY0nn7ubMkRgIdAtPX0SGt.jpeg",
                                "path": "/62/8d/628d86bd6cde8148943a81e5230825f0b9f339d42541a48371efbc58cc5787c5.jpg"
                            }
                        ]
                    },
                        //中略
                        {
                        "id": "3944351",
                        "user": "7349257",
                        "service": "fanbox",
                        "title": "01-12-22",
                        "substring": "",
                        "published": "2022-06-05T14:38:02",
                        "file": {
                            "name": "xGPJ39yPVV4CCt1lwkVVJVKN.jpeg",
                            "path": "/2d/a7/2da78096621e89e17fd27c70945cde7ff9a73d4d0c3175c1a35c3a9940739622.jpg"
                        },
                        "attachments": [
                            {
                                "name": "01-12-22玩弄赤炼-致幻香料.zip",
                                "path": "/20/5f/205fafece522b3af8aa879bc23acaf9cb32d0c1c911a15d7ad2cc436010e2475.zip"
                            }
                        ]
                    },
                ],
                "result_previews": [
                    [
                        {
                            "type": "thumbnail",
                            "server": "https://n2.kemono.cr",
                            "name": "DH057ezDhsJktxnJgm0fjQRN.jpeg",
                            "path": "/82/80/8280dffe6057e14100d2a302cbff7b76428cbc124cdafd9afc6c903c89960538.jpg"
                        },
                        {
                            "type": "thumbnail",
                            "name": "qytY0nn7ubMkRgIdAtPX0SGt.jpeg",
                            "path": "/62/8d/628d86bd6cde8148943a81e5230825f0b9f339d42541a48371efbc58cc5787c5.jpg",
                            "server": "https://n4.kemono.cr"
                        }
                    ]
                ],
                //非图片附件会在这里再出现一遍，多了server值,图片附件不会出现
                "result_attachments": [
                    [],
                    //中略
                    [
                        {
                            "path": "/20/5f/205fafece522b3af8aa879bc23acaf9cb32d0c1c911a15d7ad2cc436010e2475.zip",
                            "name": "01-12-22玩弄赤炼-致幻香料.zip",
                            "server": "https://n2.kemono.cr"
                        }
                    ],
                ],
                //根据file(实际是封面)决定，和附件无关？
                "result_is_image": [
                    true,
                    true,
                ],
                "disable_service_icons": true
            }
             */
            //默认是按时间倒序
            var existedWorkGroupIds = new HashSet<string>();
            if (user.workGroups is not null)//减少查询次数
                existedWorkGroupIds = user.workGroups.Select(x => x.id).ToHashSet();
            int offset = 0;
            int totalCount = 0;
            string service = user.service;
            DateTime latest= DateTime.MinValue;
            {
                /*
                 * {
                      "id": "5564244",
                      "name": "theobrobine",
                      "service": "patreon",
                      "indexed": "2020-09-30T06:13:38.348472",
                      "updated": "2026-02-06T05:49:51.236062",
                      "public_id": "theobrobine",
                      "relation_id": 8,
                      "has_chats": false,
                      "post_count": 455,
                      "dm_count": 0,
                      "share_count": 0,
                      "chat_count": 0
                    }
                 */
                var profile = await HttpGetJson($"{baseAPIUrl}/{user.service}/user/{user.id}/profile");
                if (profile is null || (!profile.ContainsKey("post_count")))
                {
                    LogError($"Can't Fetch posts of {user.service}/{user.id}>>{offset}");
                    return;
                }
                totalCount = profile["post_count"].Value<int>();
            }
            do
            {
                var posts = await HttpGetJArray($"{baseAPIUrl}/{user.service}/user/{user.id}/posts?o={offset}");
                if (posts is null || posts.Count < 1)
                {
                    LogError($"Can't Fetch posts of {user.service}/{user.id}>>{offset}");
                    break;
                }
                offset += posts.Count;
                foreach(var obj in posts)
                {
                    string id = obj.Value<string>("id");
                    DateTime date = obj.Value<DateTime>("published");
                    latest = date > latest ? date : latest;
                    WorkGroup workGroup;
                    if (!existedWorkGroupIds.Contains(id))//只录入新增的group,不考虑更新
                    {
                        workGroup = database.WorkGroups.Add(new WorkGroup { id=id,user=user}).Entity;
                        workGroup.title = obj.Value<string>("title");
                        if (obj["file"].ToObject<JObject>().ContainsKey("path"))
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
                    }
                    else if (date<user.fetchedTime)
                    {
                        totalCount = -1;
                        break;
                    }
                }
                // post查询改成了返回array，没有result_attachments了，不知道去哪里获取，暂时使用n1
                // foreach (var arr in posts["result_attachments"])//非图片的附件会在result_attachments中指定server(但似乎不管用哪个域名都会重定向到正确的server)
                //    foreach (var attachment in arr)
                //        await UpdateWork(attachment, service);
            }
            while (offset < totalCount);
            await database.SaveChangesAsync();
            user.fetchedTime = latest;
            await database.SaveChangesAsync();
        }
        //如果不存在则添加，存在则返回null
        public async Task<Work> TryAddWork(JToken token, string service)
        {
            string path = token.Value<string>("path");
            if (database.Works.Count(x => x.urlPath == path && x.service == service) > 0)
                return null;
            var ret = database.Works.Add(new Work { urlPath = path, service = service }).Entity;
            if (token.ToObject<JObject>().ContainsKey("server"))
                ret.urlHost = token.Value<string>("server");
            ret.name = token.Value<string>("name");
            await database.SaveChangesAsync();
            return ret;
        }
        //如果存在则更新server和name，否则什么都不做
        public async Task UpdateWork(JToken token, string service, bool without_save = true)
        {
            string path = token.Value<string>("path");
            Work ret = database.Works.Where(x => x.urlPath == path && x.service == service).ToList().FirstOrDefault();
            if (ret is null)
                return;
            if (token.ToObject<JObject>().ContainsKey("server"))
                ret.urlHost = token.Value<string>("server");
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
            return await database.WorkGroups.FirstOrDefaultAsync(x => x.id == id && x.user.service == service);
        }
        protected override async Task ApplyPendingUiOperation(PendingUiOperation operation)
        {
            switch (operation.Kind)
            {
                case PendingUiOperationKind.ResetPageExclusions:
                    {
                        if (await FindWorkGroupByDbKey(operation.TargetKey) is WorkGroup group)
                            foreach (var page in group.works.Where(x => x.Ext.IsImageExt()))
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
                        var user = await database.Users.FirstOrDefaultAsync(x => x.id == id && x.service == service);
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
            for (int try_ct = 8; try_ct >= 0; --try_ct)
            {
                try
                {
                    if (string.IsNullOrEmpty(url))
                        throw new ArgumentNullException("url");
                    if (!url.StartsWith("https"))
                        throw new ArgumentException("Not SSL");
                    using (HttpResponseMessage response = await httpClient.GetAsync(url))
                    {
                        //未知错误
                        CheckStatusCode(response);
                        //正常
                        return await response.Content.ReadAsStringAsync();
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
            return null;
        }
        //获取illustGroup的content以获取外链
        private async Task FetchWorkGroup(WorkGroup illustGroup)
        {
            /*
             {
            "post": {
                "id": "3944351",
                "user": "7349257",
                "service": "fanbox",
                "title": "01-12-22",
                "content": "",
                "embed": {},
                "shared_file": false,
                "added": "2024-05-17T15:53:55.003267",
                "published": "2022-06-05T14:38:02",
                "edited": "2022-09-04T13:34:53",
                "file": {
                    "name": "xGPJ39yPVV4CCt1lwkVVJVKN.jpeg",
                    "path": "/2d/a7/2da78096621e89e17fd27c70945cde7ff9a73d4d0c3175c1a35c3a9940739622.jpg"
                },
                "attachments": [
                    {
                        "name": "01-12-22玩弄赤炼-致幻香料.zip",
                        "path": "/20/5f/205fafece522b3af8aa879bc23acaf9cb32d0c1c911a15d7ad2cc436010e2475.zip"
                    }
                ],
                "poll": null,
                "captions": null,
                "tags": null,
                "next": "3809815",
                "prev": "3944360"
            },
            "attachments": [
                {
                    "server": "https://n2.kemono.cr",
                    "name": "01-12-22玩弄赤炼-致幻香料.zip",
                    "extension": ".zip",
                    "name_extension": ".zip",
                    "stem": "205fafece522b3af8aa879bc23acaf9cb32d0c1c911a15d7ad2cc436010e2475",
                    "path": "/20/5f/205fafece522b3af8aa879bc23acaf9cb32d0c1c911a15d7ad2cc436010e2475.zip"
                }
            ],
            "previews": [
                {
                    "type": "thumbnail",
                    "server": "https://n4.kemono.cr",
                    "name": "xGPJ39yPVV4CCt1lwkVVJVKN.jpeg",
                    "path": "/2d/a7/2da78096621e89e17fd27c70945cde7ff9a73d4d0c3175c1a35c3a9940739622.jpg"
                }
            ],
            "videos": [],
            "props": {
                "flagged": 0,
            }
        }*/
            // 带有视频附件的，视频附件可能会同时出现在videos和attachments里
            /*{
              "post": {
                "id": "139824726",
                "user": "18156693",
                "service": "patreon",
                "title": "EVE - Doggy - 4K",
                "content": "<p>Alt version of Tifa video<br>VA: <a href=\"https://twitter.com/PleasedByViolet\" rel=\"noopener noreferrer\">twitter.com/PleasedByViolet</a><br>Sound: <a href=\"https://twitter.com/lerico213\" rel=\"noopener noreferrer\">twitter.com/lerico213</a></p>",
                "embed": {
                },
                "shared_file": false,
                "added": "2025-10-15T05:51:39.108071",
                "published": "2025-09-26T21:47:14",
                "edited": "2025-09-26T21:47:14",
                "file": {
                  "name": "previewgif.gif",
                  "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                },
                "attachments": [
                  {
                    "name": "EVE_Doggy_09-25_4K.mp4",
                    "path": "/97/2f/972f1bb7694ed6a29eef2fd45843fee590e03817205584d194f9d683bb06f058.mp4"
                  },
                  {
                    "name": "previewgif.gif",
                    "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                  }

                ],
                "poll": null,
                "captions": null,
                "tags": null,
                "incomplete_rewards": null,
                "next": "139824621",
                "prev": "140314992"
              },
              "attachments": [
                {
                  "server": "https://n1.kemono.cr",
                  "name": "EVE_Doggy_09-25_4K.mp4",
                  "extension": ".mp4",
                  "name_extension": ".mp4",
                  "stem": "972f1bb7694ed6a29eef2fd45843fee590e03817205584d194f9d683bb06f058",
                  "path": "/97/2f/972f1bb7694ed6a29eef2fd45843fee590e03817205584d194f9d683bb06f058.mp4"
                }

              ],
              "previews": [
                {
                  "type": "thumbnail",
                  "server": "https://n4.kemono.cr",
                  "name": "previewgif.gif",
                  "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                },
                {
                  "type": "thumbnail",
                  "server": "https://n4.kemono.cr",
                  "name": "previewgif.gif",
                  "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                }

              ],
              "videos": [
                {
                  "index": 0,
                  "path": "/97/2f/972f1bb7694ed6a29eef2fd45843fee590e03817205584d194f9d683bb06f058.mp4",
                  "name": "EVE_Doggy_09-25_4K.mp4",
                  "extension": ".mp4",
                  "name_extension": ".mp4",
                  "server": "https://n1.kemono.cr"
                }

              ],
              "props": {
                "flagged": null,
                "revisions": [
                  [
                    0,
                    {
                      "id": "139824726",
                      "user": "18156693",
                      "service": "patreon",
                      "title": "EVE - Doggy - 4K",
                      "content": "<p>Alt version of Tifa video<br>VA: <a href=\"https://twitter.com/PleasedByViolet\" rel=\"noopener noreferrer\">twitter.com/PleasedByViolet</a><br>Sound: <a href=\"https://twitter.com/lerico213\" rel=\"noopener noreferrer\">twitter.com/lerico213</a></p>",
                      "embed": {
                      },
                      "shared_file": false,
                      "added": "2025-10-15T05:51:39.108071",
                      "published": "2025-09-26T21:47:14",
                      "edited": "2025-09-26T21:47:14",
                      "file": {
                        "name": "previewgif.gif",
                        "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                      },
                      "attachments": [
                        {
                          "name": "EVE_Doggy_09-25_4K.mp4",
                          "path": "/97/2f/972f1bb7694ed6a29eef2fd45843fee590e03817205584d194f9d683bb06f058.mp4"
                        },
                        {
                          "name": "previewgif.gif",
                          "path": "/fa/2d/fa2ddfbbcc34b27732bd482f12d6c7cebc15d5dda94b6ffc76c30a4b3658e0aa.gif"
                        }

                      ],
                      "poll": null,
                      "captions": null,
                      "tags": null,
                      "incomplete_rewards": null,
                      "next": "139824621",
                      "prev": "140314992"
                    }

                  ]
                ]
              }
            }

             */
            var doc = await HttpGetJson($"{baseAPIUrl}/{illustGroup.service}/user/{illustGroup.user.id}/post/{illustGroup.id}");
            if (doc is null || !doc.ContainsKey("post"))
            {
                Log($"Can't Fetch IllustGroup :{illustGroup.id} {illustGroup.service}");
                return;
            }
            illustGroup.fetched = false;
            illustGroup.desc=doc["post"].Value<string>("content");
            if (doc["post"]["embed"].ToObject<JObject>().ContainsKey("url"))
                illustGroup.embedUrl = doc["post"]["embed"].Value<string>("url");
            await database.SaveChangesAsync();
            if(illustGroup.user.dowloadExternalWorks)
                await ParseGroupContent(illustGroup);
            illustGroup.fetched = true;
            await database.SaveChangesAsync();
            //Log($"Fetch IllustGroup Done:{illustGroup.id} {illustGroup.title}");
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

        private static string GetDownloadQueueKey(KemonoBaseWork work)
        {
            return work switch
            {
                Work w => $"Work|{w.service}|{w.urlPath}",
                ExternalWork w => $"ExternalWork|{(int)w.type}|{w.id}",
                _ => throw new ArgumentException($"Unsupported Kemono work type: {work.GetType().FullName}")
            };
        }

        private async Task<KemonoBaseWork> LoadDownloadQueueWork(string key)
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
        private void SyncLocalFile(bool syncFavorites)
        {
            // 查找tmp目录，将所有应下载的文件加入队列
            {
                var illustGroups = (from illustGroup in database.WorkGroups
                                    where illustGroup.fetched == true
                                           && (illustGroup.fav || !illustGroup.readed)
                                           && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                    select illustGroup).ToList();
                var tmp = downloadQueue.Count;
                foreach (var workGroup in illustGroups)//对收藏或未读的作品
                {
                    var works = new List<KemonoBaseWork>();
                    // 仅含Dettach类型的workGroup不会进入浏览队列，如果检测到所有work都是Dettach类型且已下载过，就标记为readed以避免重复扫描
                    // 无视下载类型开关, 以防之后要变更下载的类型。
                    if (workGroup.works.All(work => work.Dettached && work.DettachDownloaded)
                        && workGroup.externalWorks.All(work => work.Dettached && work.DettachDownloaded))                                
                    {
                        workGroup.DettachDownloaded = true;
                        continue;
                    }
                    if (workGroup.user.downloadAttachmentVideos)
                        works.AddRange(workGroup.works.Where(work => work.Ext.IsVideo()));
                    if (workGroup.user.downloadAttachmentImages)
                        works.AddRange(workGroup.works.Where(work => work.Ext.IsImageExt()));
                    if (workGroup.user.dowloadExternalWorks)
                        works.AddRange(workGroup.externalWorks);
                    foreach (var work in works)
                    {
                        var key = GetDownloadQueueKey(work);
                        if (workGroup.fav == false || work.excluded == false)//没有排除
                            if (!downloadQueue.Contains(key)) //不在下载队列
                                if (!File.Exists($"{download_dir_tmp}/{work.TmpSubPath}"))  // 不在本地
                                    if(!(work.Dettached && work.DettachDownloaded)) // 不是之前下载过的dettach类型
                                        downloadQueue.Add(key);
                    } 
                }
                PendingDownloadCount = downloadQueue.Count;
                if (downloadQueue.Count > tmp)
                    Log($"Update Download Queue {tmp}=>{downloadQueue.Count}");
            }
            database.SaveChanges();
            //整理Fav文件夹
            if (syncFavorites)
            {
                var favoriteDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(download_dir_fav) };
                foreach (var user in database.Users.ToList().Where(x => x.AuthorStorageName != null))
                    favoriteDirectories.Add(Path.Combine(download_dir_unified_fav, user.AuthorStorageName, "kemono"));
                var existedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in favoriteDirectories)
                    if (Directory.Exists(dir))
                        existedFiles.UnionWith(Directory.GetFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true }));
                var illustGroups = (from illustGroup in database.WorkGroups
                                    where illustGroup.fav
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                    foreach (var illust in illustGroup.works)
                        if (!illust.Dettached) // 一个group中可能同时存在图片和dettach类型
                        {
                            var favDirectory = illust.GetGroup.user.AuthorStorageName == null ? download_dir_fav : download_dir_unified_fav;
                            var tmp_path = Path.GetFullPath($"{download_dir_tmp}/{illust.TmpSubPath}");
                            var fav_path = Path.GetFullPath(Path.Combine(favDirectory, illust.FavSubPath));
                            if (!illust.excluded)
                            {
                                if (existedFiles.Contains(fav_path))
                                    existedFiles.Remove(fav_path);
                                else
                                    CopyFile(tmp_path, fav_path);
                            }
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
                var workGroups = (from illustGroup in database.WorkGroups
                                    where illustGroup.readed && illustGroup.fetched && !illustGroup.fav
                                    select illustGroup).ToList();
                foreach (var workGroup in workGroups)
                {
                    foreach (var work in workGroup.works)
                        if (!work.Dettached)
                            ct += DeleteFile($"{download_dir_tmp}/{work.TmpSubPath}");
                }
                if (ct > 0)
                    Log($"Delete from tmp:{ct}");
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
                                    where illustGroup.fetched && illustGroup.readed == false && illustGroup.fav == false
                                       && illustGroup.user.followStatus == UserFollowQueueStatus.Followed
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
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
                                    where illustGroup.fetched && illustGroup.fav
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
                                    where illustGroup.fetched && (!illustGroup.readed || illustGroup.fav)
                                       && illustGroup.user.id == id && illustGroup.user.service == service
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    if (illustGroup.user.downloadAttachmentImages&&illustGroup.works.Count>0)
                    {
                        var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                        if (exploreFile.validPageCount() > 0)
                            result.Add(exploreFile);
                    }
                    //目前从外链下载的都是视频，不在此浏览
                    //else if (illustGroup.user.dowloadExternalWorks&& illustGroup.externalWorks is not null&& illustGroup.externalWorks.Count>0)
                    //    result.Add(new ExplorerExternalFile(illustGroup, download_dir_tmp));
                }
            }
            result.Sort((l, r) => (l as ExplorerFile).illustGroup.title.CompareTo((r as ExplorerFile).illustGroup.title));
            return result;
        }

        //获取作品列表
        private async Task FetchUserAndIllustGroups()
        {
            //注意linq语句产生的Iqueryable不是立即返回，而是一直占用连接,此期间无法进行其它查询
            //加上ToList令查询完成后再执行循环
            //获取follow/queue作者的作品
            foreach (var user in (from user in database.Users
                                  where user.followStatus != UserFollowQueueStatus.None
                                  select user).ToList())
                await FetchWorkGroupListByUser(user);
            Log("Fetch User Done");
            foreach (var illustGroup in (from illustGroup in database.WorkGroups
                                         where illustGroup.fetched == false && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                         select illustGroup).ToList())
                await FetchWorkGroup(illustGroup);
            Log("Fetch Groups Done");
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
#if false
            //和pixiv不同，请求次数很少，除了下载图片不需要使用队列
            //由于hitomi不提供浏览收藏等数据，通过tag或搜索获得的作品良莠不齐，因此只做关注作者相关功能，不做随机浏览队列
            int last_daily_task = DateTime.Now.Day;
            await ApplyPendingUiOperations();
            if (enableScheduleTasks)
                SyncLocalFile(syncFavorites: false);
            await RunPendingAndScheduleLoop(
                ApplyPendingUiOperations,
                async () =>
                {
                    //await ReloadDb();
                    if (DateTime.Now.Day != last_daily_task)//每日一次
                    {
                        last_daily_task = DateTime.Now.Day;
                        await FetchUserAndIllustGroups();
                        await ApplyPendingUiOperations();
                        SyncLocalFile(syncFavorites: DateTime.Today.DayOfWeek == DayOfWeek.Monday);
                        if (DateTime.Now.DayOfWeek == DayOfWeek.Sunday) //每周一次
                        {
                            foreach (var user in database.Users.ToList())//更新作者
                                await FetchUser(user.id, user.service);
                        }
                    }
                    //同时下载太多503
                    await ProcessIllustDownloadQueue(downloadQueue, 40);
                    PendingDownloadCount = downloadQueue.Count;
                },
                new TimeSpan(0, 30, 0),
                enableScheduleTasks);
#else
            var lastScheduleDate = DateTime.Today;
            await RunPendingAndScheduleLoop(
                ApplyPendingUiOperations,
                () =>
                {
                    var today = DateTime.Today;
                    SyncLocalFile(syncFavorites: today != lastScheduleDate && today.DayOfWeek == DayOfWeek.Monday);
                    lastScheduleDate = today;
                    return Task.CompletedTask;
                },
                new TimeSpan(0, 30, 0),
                enableScheduleTasks);
#endif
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
        private async Task<bool> CheckURL(string url)
        {
            if (url == "" || url is null)
                return false;
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Head, url))
                using (var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
                    if (response.IsSuccessStatusCode)
                    {
                        if (response.Content.Headers.Contains("Content-Length"))
                        {
                            //单位:byte，排除小于200KB的音频，以避免坑爹的情况，如RJ066580
                            var len = Int64.Parse(response.Content.Headers.GetValues("Content-Length").First());
                            return len > 0;
                        }
                        else//有的content类型不带length
                            return true;
                    }
            }
            catch (Exception )
            {
                //请求失败什么都不做
            }
            return false;
        }
        //对于attachments中没有提供server的，从n1~n4挨个尝试，计入tmpHost
        private async Task<bool> ElectWorkURLHost(Work work)
        {
            if (!string.IsNullOrEmpty(work.urlHost))
                return true;
            if (!string.IsNullOrEmpty(work.tmpHost))
                return true;
            for (int i=1;i<=4;++i)
            {
                var host = $"https://n{i}.{baseHost}";
                var url=Work.combineDownloadURL(host, work.urlPath);
                if (await CheckURL(url))
                {
                    work.tmpHost = host;
                    return true;
                }

            }
            return false;
        }

        private async Task ProcessIllustDownloadQueue(List<string> workList, int limit = -1)
        {
            try
            {
                var download_illusts = new List<(string key, KemonoBaseWork work)>();
                var ignore_illusts = new List<string>();
                int download_ct = 0;
                bool externalDownloadFailed = false;
                foreach (var key in workList.ToList())
                {
                    var work = await LoadDownloadQueueWork(key);
                    if (work is null)
                    {
                        ignore_illusts.Add(key);
                        continue;
                    }
                    var path = Path.Combine(download_dir_tmp, work.TmpSubPath);
                    var dir = Path.GetDirectoryName(path).Replace('\\','/');
                    var filename = Path.GetFileName(path);
                    var ext = work.Ext;
                    var addResult = DownloadAddResult.Added;
                    if(ext.IsImageExt() && work is Work)
                    {
                        if(!await ElectWorkURLHost(work as Work))
                            LogError($"Fail to find valid host1 from n1~n4:work {(work as Work).urlPath}");
                        addResult = await downloader.Add(work, download_dir_tmp);
                    }
                    else if (ext.IsVideo() && work is Work)
                    {
                        if (!await ElectWorkURLHost(work as Work))
                            LogError($"Fail to find valid host2 from n1~n4:work {(work as Work).urlPath}");
                        addResult = await downloader.Add(work, download_dir_tmp);
                    }
                    else if (ext.IsVideo() && work is ExternalWork)
                    {
                        if (!File.Exists(path))
                        {
                            addResult = await downloader.Add(work, download_dir_tmp);
                            if (addResult == DownloadAddResult.Failed)
                                externalDownloadFailed = true;
                        }
                    }
                    else if (ext.IsZip())
                    {
                        ignore_illusts.Add(key);//暂定：直接忽略压缩包
                        continue;
                    }
                    else
                    {
                        ignore_illusts.Add(key);
                        continue;
                    }
                    if (addResult == DownloadAddResult.TryLater)
                        continue;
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
                // Mega 的等待函数不抛出下载异常，更新完成状态前统一检查外链文件。
                foreach (var (key, illust) in download_illusts)
                    if (illust is ExternalWork && !File.Exists(Path.Combine(download_dir_tmp, illust.TmpSubPath)))
                        externalDownloadFailed = true;
                if (externalDownloadFailed)
                    throw new IOException("External work download failed.");
                //检查结果，以本地文件为准，无视aria2和函数的返回
                {
                    int success_ct = 0;
                    //var fail_illustGroup=new HashSet<WorkGroup>();
                    foreach (var (key, illust) in download_illusts)
                    {
                        var path = $"{download_dir_tmp}/{illust.TmpSubPath}";
                        if (!File.Exists(path))
                        {
//                            Log($"Download Fail: {illust.url}");
                            workList.Remove(key);//移到队末并重置url
                            workList.Add(key);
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
                    Log($"Process Download Queue: {success_ct}/{download_illusts.Count} Success, {downloadQueue.Count} Left.");
                }
            }
            catch (Exception e)
            {
                LogError(e.Message);
                throw;
            }
        }

    }
}
