using Microsoft.AspNetCore.WebUtilities;
using Microsoft.ClearScript.V8;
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
using System.Threading;
using Microsoft.EntityFrameworkCore;

namespace PictureSpider.Hitomi
{
    public partial class Server : BaseServerWithBackgroundDB<Database>, IDisposable
    {
        private HttpClient httpClient;
        //private string base_host = "hitomi.la";
        //private string base_host_ltn = "ltn.hitomi.la";
        //private string baseUrl = "https://hitomi.la";
        private string baseUrlLtn = "https://ltn.hitomi.la";
        private string tmpUrlLtn = "https://ltn.gold-usergeneratedcontent.net";
        private string commonjs = "";
        private string myjs = "";

        private string download_dir_root = "";
        private string download_dir_tmp = "";
        private string download_dir_fav = "";
        Aria2DownloadQueue downloader;
        private List<int> downloadQueue = new List<int>();//计划下载的illustid,线程不安全,只在RunSchedule里使用
        public Server(Config config): base(config, config.HitomiConnectStr)
        {
            logPrefix = "H";
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            var handler = new HttpClientHandler()
            {
                MaxConnectionsPerServer = 256,
                UseCookies = true,
                Proxy = new WebProxy(config.Proxy, false)
            };
            handler.ServerCertificateCustomValidationCallback = delegate { return true; };
            httpClient = new HttpClient(handler);
            httpClient.Timeout = new TimeSpan(0, 0, 35);
            httpClient.DefaultRequestHeaders.Accept.ParseAdd("*/*");
            httpClient.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8,ja;q=0.7");
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/116.0.0.0 Safari/537.36");
            httpClient.DefaultRequestHeaders.Add("Connection", "keep-alive");
            //httpClient.DefaultRequestHeaders.Referrer=new Uri("https://hitomi.la/artist/muk-all.html?page=3");            

            download_dir_root = config.HitomiDownloadDir;
            download_dir_fav = Path.Combine(download_dir_unified_fav, "Hitomi");
            download_dir_tmp = download_dir_root;
            downloader = new Aria2DownloadQueue(Downloader.DownloaderPostfix.Hitomi, config.Proxy, "https://hitomi.la",1);
            foreach (var dir in new List<string> { download_dir_root, download_dir_tmp, download_dir_fav })
                if (!Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
        }
        public void Dispose()
        {
            httpClient.Dispose();            
        }
#pragma warning disable CS1998 // 此异步方法缺少 "await" 运算符，将以同步方式运行
#pragma warning disable CS0162 // 检测到无法访问的代码
        public override async Task Init()
        {
#if DEBUG
            _ = Task.Run(() => RunSchedule(false));
            return;
#endif
            PrepareJS();
            //await downloader.Add("https://w1.gold-usergeneratedcontent.net/1744372802/1422/6b877ce71b6aea13b7603720bbb623a4deb730c7bfaddcef2fb5030591ada8e5.webp", "E:\\", $"1.avif");
            //await downloader.WaitForAll();
            /*
            var list = database.Illusts.Where(x => x.Id == 818743).ToList<Illust>();
            await ProcessIllustDownloadQueue(list,-1);*/
            _ = Task.Run(() => RunSchedule(true));
        }
#pragma warning restore CS0162
#pragma warning restore CS1998
        private async Task RunSchedule(bool enableScheduleTasks)
        {
            //和pixiv不同，请求次数很少，除了下载图片不需要使用队列
            //由于hitomi不提供浏览收藏等数据，通过tag或搜索获得的作品良莠不齐，因此只做关注作者相关功能，不做随机浏览队列
            int last_daily_task = DateTime.Now.Day;
            bool forceRefreshUrl = false;

            await ApplyPendingUiOperations();
            if (enableScheduleTasks)
                await SyncLocalFile(syncFavorites: false);

            await RunPendingAndScheduleLoop(
                ApplyPendingUiOperations,
                async () =>
            {
                if (DateTime.Now.Day != last_daily_task)//每日一次
                {
                    last_daily_task = DateTime.Now.Day;
                    await FetchUserAndIllustGroups();
                    await ApplyPendingUiOperations();
                    await SyncLocalFile(syncFavorites: DateTime.Now.DayOfWeek == DayOfWeek.Monday);
                }
                //同时下载太多503，aria2c多线程下载时也会产生很多503
                await ApplyPendingUiOperations();
                await ProcessIllustDownloadQueue(downloadQueue, 32, forceRefreshUrl);
                PendingDownloadCount = downloadQueue.Count;
                forceRefreshUrl = !forceRefreshUrl;
            }, new TimeSpan(0,30, 0), enableScheduleTasks);
        }
        private async Task WEBP2JPGorGIF(Illust illust)
        {
            //自带Image读取webp会直接报out of memeory,浏览时再转换格式又会卡，所以提前把webp都转成其它格式
            var path = $"{download_dir_tmp}/{illust.fileName}{illust.ext}";
            try
            {
                using (SixLabors.ImageSharp.Image webp = SixLabors.ImageSharp.Image.Load(path))
                {
                    SixLabors.ImageSharp.Formats.IImageEncoder encoder = null;
                    if (webp.Frames.Count > 1)//动图
                    {
                        illust.ext = ".gif";
                        encoder = new SixLabors.ImageSharp.Formats.Gif.GifEncoder();
                        if (webp.Frames.First().Metadata.GetGifMetadata().FrameDelay == 0)//FrameDelay为0时，有些软件如PicMos能正常播放动画，但是本程序无法播放，因此重设为3
                            webp.Frames.First().Metadata.GetGifMetadata().FrameDelay = 3;
                    }
                    else
                    {
                        encoder = new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder();
                        illust.ext = ".jpg";
                    }
                    var new_path = $"{download_dir_tmp}/{illust.fileName}{illust.ext}";
                    if(File.Exists(new_path))
                        File.Delete(new_path);
                    using (var tmpStream = new FileStream(new_path, FileMode.OpenOrCreate))
                        webp.Save(tmpStream, encoder);
                    if (!File.Exists(new_path))
                        throw new Exception("Can't Transform webp/unkown issue.");
                    File.Delete(path);
                    await database.SaveChangesAsync();
                }
            }
            catch (ImageFormatException)
            {
                //损坏的文件，直接删除
                Log($"Can't Transform webp.Delete Invalid File:{path}");
                File.Delete(path);
            }
            catch (Exception e)
            {
                LogError("Can't Transform webp:" + path);
                LogError(e.Message);
                throw;
            }
        }
        //下载(加入队列)应当下载的图片，将收藏的作品加入fav文件夹，从fav中删除多余的文件,从tmp中删除已读
        private async Task SyncLocalFile(bool syncFavorites)
        {
            //下载
            {
                
                var illustGroups = (from illustGroup in database.IllustGroups
                                    where illustGroup.fetched == true
                                           && illustGroup.downloadStatus == DownloadStatus.Downloading
                                           && !illustGroup.isCollection
                                           && (illustGroup.fav || !illustGroup.readed)
                                           && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                    select illustGroup).ToList();
                var tmp = downloadQueue.Count;
                var downloadOrder = new Dictionary<int, int>();
                foreach (var illustGroup in illustGroups
                    .OrderBy(x => x.user.followStatus == UserFollowQueueStatus.Followed && !x.readed && !x.fav ? 0 : x.user.followStatus == UserFollowQueueStatus.Queued ? 1 : 2)
                    .ThenBy(x => x.title).ThenBy(x => x.Id))//Main、作者队列、其它作品
                {
                    bool complete = true;
                    foreach (var illust in illustGroup.illusts.OrderBy(x => x.index))
                    {
                        downloadOrder[illust.Id] = downloadOrder.Count;
                        if (illust.excluded)
                            continue;
                        bool queued = downloadQueue.Contains(illust.Id);
                        if (!queued && !File.Exists($"{download_dir_tmp}/{illust.fileName}{illust.ext}"))
                        {
                            downloadQueue.Add(illust.Id);
                            queued = true;
                        }

                        if (queued || illust.ext == ".webp") // 补转成功后再确认最终文件。
                            complete = false;
                    }
                    illustGroup.downloadStatus = complete ? DownloadStatus.Downloaded : DownloadStatus.Downloading;
                }
                downloadQueue = downloadQueue.OrderBy(id => downloadOrder.GetValueOrDefault(id, int.MaxValue)).ToList();
                PendingDownloadCount = downloadQueue.Count;
                if (downloadQueue.Count > tmp)
                    Log($"Update Download Queue {tmp}=>{downloadQueue.Count}");
            }
            //转换格式，正常应该是下载完立刻转换，但是种种原因可能产生一些漏网之鱼
            //因为这会改变ext，需要放到整理Fav文件夹前面
            {
                var illusts = (from illust in database.Illusts
                               where illust.ext == ".webp"
                               select illust).ToList();
                var tmp = downloadQueue.Count;
                foreach (var illust in illusts)//如果收藏或未读的作品
                    if (File.Exists($"{download_dir_tmp}/{illust.fileName}{illust.ext}"))
                        await WEBP2JPGorGIF(illust);
            }
            //整理Fav文件夹
            if (syncFavorites)
            {
                var favoriteDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Path.GetFullPath(download_dir_fav) };
                foreach (var user in database.Users.ToList().Where(x => x.AuthorStorageName != null))
                    favoriteDirectories.Add(Path.Combine(download_dir_unified_fav, user.AuthorStorageName, "hitomi"));
                var existedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var dir in favoriteDirectories)
                    if (Directory.Exists(dir))
                        existedFiles.UnionWith(Directory.GetFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true }));
                var illustGroups = (from illustGroup in database.IllustGroups
                                    where illustGroup.fav
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    var favDirectory = illustGroup.user.AuthorStorageName == null
                        ? Path.Combine(download_dir_fav, illustGroup.user.displayText)
                        : Path.Combine(download_dir_unified_fav, illustGroup.user.AuthorStorageName, "hitomi");
                    foreach (var illust in illustGroup.illusts)
                    {
                        var file_name = $"{illust.fileName}{illust.ext}";
                        var tmp_path = Path.GetFullPath($"{download_dir_tmp}/{illust.fileName}{illust.ext}");
                        var fav_path = Path.GetFullPath(Path.Combine(favDirectory, file_name));
                        if (!illust.excluded)
                        {
                            if (existedFiles.Contains(fav_path))//从existedFiles中移除
                                existedFiles.Remove(fav_path);
                            else
                                CopyFile(tmp_path, fav_path);
                        }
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
                int ct= 0;
                var illustGroups = (from illustGroup in database.IllustGroups
                                    where illustGroup.readed && illustGroup.fetched && !illustGroup.fav
                                        && (illustGroup.downloadStatus == DownloadStatus.Downloading || illustGroup.downloadStatus == DownloadStatus.Downloaded)
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    bool complete = true;
                    foreach (var path in database.Entry(illustGroup).Collection(x => x.illusts).Query()
                        .Select(x => download_dir_tmp + "/" + x.fileName + x.ext))
                    {
                        if (File.Exists(path))
                        {
                            int deleted = DeleteFile(path);
                            ct += deleted;
                            complete &= deleted != 0;
                        }
                    }
                    if (complete)
                        illustGroup.downloadStatus = DownloadStatus.Deleted;
                }
                if(ct>0)
                    Log($"Delete from tmp:{ct}");
            }
            await database.SaveChangesAsync();
        }
        private async Task ProcessIllustDownloadQueue(List<int> illustList, int limit = -1, bool forceRefreshUrl = false)
        {
            try
            {
                var download_illusts = new List<Illust>();
                var refreshedIllustGroups = new HashSet<int>();
                int download_ct = 0;
                foreach (var illustId in illustList.ToList())
                {
                    var illust = await database.Illusts
                        .Include(x => x.illustGroup)
                        .ThenInclude(x => x.illusts)
                        .FirstOrDefaultAsync(x => x.Id == illustId);
                    if (illust is null)
                    {
                        illustList.Remove(illustId);
                        continue;
                    }
                    if (illust.illustGroup.downloadStatus == DownloadStatus.Deleted
                        || (illust.illustGroup.readed && !illust.illustGroup.fav))
                    {
                        illustList.Remove(illustId);
                        continue;
                    }
                    if (illust.excluded)
                    {
                        illustList.Remove(illustId);
                        continue;
                    }
                    //是否应当下载在外部判断
                    if ((forceRefreshUrl && refreshedIllustGroups.Add(illust.illustGroup.Id)) || illust.url == "")//重新计算url
                        await CalcIllustURL(illust.illustGroup);
                    if (illust.illustGroup.isCollection)
                    {
                        illustList.Remove(illustId);
                        continue;
                    }
                    if (string.IsNullOrEmpty(illust.url) || !illust.ResetEXTByURL())//下载前重新获取ext，因为本地文件会被转换格式，如果下载后又丢失文件，ext就和url不符
                    {
                        LogError($"Skip download because url is empty:{illust.illustGroup.Id} {illust.fileName}");
                        illustList.Remove(illust.Id);
                        illustList.Add(illust.Id);
                        continue;
                    }
                    await database.SaveChangesAsync();
                    await downloader.Add(illust.url, download_dir_tmp, $"{illust.fileName}{illust.ext}");
                    await Task.Delay(500);
                    download_ct++;
                    download_illusts.Add(illust);
                    if (limit >= 0 && download_ct >= limit)
                        break;
                }
                //等待完成并查询状态
                await downloader.WaitForAll();
                //检查结果，以本地文件为准，无视aria2和函数的返回
                {
                    int success_ct = 0;
                    var fail_illustGroup=new HashSet<IllustGroup>();
                    foreach (var illust in download_illusts)
                    {
                        var path = $"{download_dir_tmp}/{illust.fileName}{illust.ext}";
                        if (!File.Exists(path))
                        {
                            Log($"Download Fail: {path} {illust.url}");
                            illustList.Remove(illust.Id);//移到队末并重置url
                            illustList.Add(illust.Id);
                            fail_illustGroup.Add(illust.illustGroup);
                            //throw new Exception("debug");
                        }
                        else
                        {
                            success_ct++;
                            illustList.Remove(illust.Id);
                            //转换格式
                            if (illust.ext ==".webp")//一定是小写，不需要.ToLower()
                                await WEBP2JPGorGIF(illust);
                        }
                    }
                    //下载失败可能是由于gg.js过期，此时该illustGroup的其它图片可能还在下载队列前端，重新获取一遍url以避免过多的下载失败
                    fail_illustGroup.ToList().ForEach(async x=>await CalcIllustURL(x));
                    Log($"Process Download Queue: {success_ct}/{download_illusts.Count} Success, {downloadQueue.Count} Left.");
                }
            }
            catch (Exception e)
            {
                LogError(e.Message);
                throw;
            }
        }
        //获取图片真实地址时使用的js不会经常变化，因此只在启动程序时获取一次
        private void PrepareJS()
        {
            commonjs = "";
            {
                //common.js有一些自动执行的代码没有卵用，不提供对应环境又会报错，需要去掉
                //自动处理js太麻烦了，此处选择手动处理后在本地存一份(作为嵌入资源)
                //需要在本地common.js的属性->生成操作里选择嵌入资源
                //更新common.js时需要去除顶层代码和document相关
                //var commonJS = await HttpGet($"{base_url_ltn}/common.js");
                var assembly = Assembly.GetExecutingAssembly();
                using (var stream = assembly.GetManifestResourceStream("PictureSpider.Resources.common.js"))
                    using(var reader = new StreamReader(stream))
                        commonjs=reader.ReadToEnd();
            }
            //gg.js随时间变动
            //var ggJS = await HttpGet($"{baseUrlLtn}/gg.js");
            //common在前，因为common.js中定义了gg对象，gg.js中只有赋值
            // 出于某种原因，某些illustgroup作者为空但是关联到作者了，可能是后面编辑过 eg.https://hitomi.la/imageset/painter%E5%85%AD%E5%8F%B7-82887646--%7C-2025-01-14-%E6%97%A5%E6%9C%AC%E8%AA%9E-3195302.html#1
            myjs = @"
                        var gid=galleryinfo.id;
                        var myurl=[];
                        var myhash=[];
                        var myartists=[];
                        var mytitle=galleryinfo.japanese_title || galleryinfo.title;
                        for(let file of galleryinfo.files){{
                            var src=url_from_url_from_hash(galleryinfo.id,file,'{0}');
                            myurl.push(src);
                            myhash.push(file.hash);
                        }}
                        if (galleryinfo.artists)
                            for(let artInfo of galleryinfo.artists){{
                                myartists.push(artInfo.artist);
                            }}
                        ";
        }
        public async Task CalcIllustURL(IllustGroup illustGroup)
        {
            if (illustGroup.isCollection)
                return;
            //从https://ltn.hitomi.la/galleries/2360191.js获取galleryInfo,在reader.js中解析，用到了common.js和gg.js
            //图片路径形如https://[子域名].hitomi.la/webp/[常数]/[根据hash计算]/[hash].[扩展名]
            //借用common.js/gg.js，加上一段自己的js计算出图片路径
            //其中gg.js内容会随时间变化，导致图片地址变化
            var groupJS = await FetchJSByIllustGroupId(illustGroup.Id,"webp");
            if (string.IsNullOrEmpty(groupJS))
                return;
            using (var engine = new V8ScriptEngine())
            {
                //注意顺序。要用\n隔开
                engine.Execute(groupJS);
                var urls = engine.Script.myurl;
                // 作者超过 5 位视为合集；复用下载元数据判断，不额外请求作者列表。
                if (engine.Script.myartists.length > 5)
                {
                    illustGroup.isCollection = true;
                    await database.SaveChangesAsync();
                    Log($"Skip collection:{illustGroup.Id}, authors:{engine.Script.myartists.length}");
                    return;
                }
                var illusts = illustGroup.illusts.ToList();
                //同一个illustGroup里也可能有相同hash的图片,此处不能用hash查找要用index
                illusts.Sort((l, r) =>l.index.CompareTo(r.index));

                for (var i = 0; i < urls.length&&i<illusts.Count; ++i)
                {
                    var illust = illusts[i];
                    illust.url = urls[i] as string;
                }
            }
            await database.SaveChangesAsync();
        }
#pragma warning disable CS1998 // 此异步方法缺少 "await" 运算符，将以同步方式运行
        public async override Task<List<ExplorerQueue>> GetExplorerQueues()
#pragma warning restore CS0162
        {
            var ret=new List<ExplorerQueue>();
            ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.Fav, "0", "Fav"));
            ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.Main, "0", "Main"));
            using var db = NewDbContext(true);
            foreach (var user in db.Users.AsNoTracking().Where(x => x.followStatus == UserFollowQueueStatus.Queued).OrderBy(x => x.name).ToList())
                ret.Add(new ExplorerQueue(ExplorerQueue.QueueType.User, user.name, user.name));
            return ret;
        }
        public async override Task<List<ExplorerFileBase>> GetExplorerQueueItems(ExplorerQueue queue)
        {
            var result =new List<ExplorerFileBase>();
            using var db = NewDbContext(true);
            if(queue.type == ExplorerQueue.QueueType.Main)
            {
                var illustGroups=(from illustGroup in db.IllustGroups.AsNoTracking()
                                     .Include(x => x.user)
                                     .Include(x => x.illusts)
                                 where illustGroup.fetched
                                    && !illustGroup.isCollection
                                    && illustGroup.user.followStatus == UserFollowQueueStatus.Followed
                                    && illustGroup.readed == false
                                    && illustGroup.fav == false
                                 select illustGroup).ToList();
                foreach(var illustGroup in illustGroups)
                {
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    result.Add(exploreFile);
                }
            }
            else if(queue.type==ExplorerQueue.QueueType.Fav)
            {
                var illustGroups = (from illustGroup in db.IllustGroups.AsNoTracking()
                                        .Include(x => x.user)
                                        .Include(x => x.illusts)
                                    where illustGroup.fetched && illustGroup.fav
                                       && !illustGroup.isCollection
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    result.Add(exploreFile);
                }
            }
            else
            {
                var illustGroups = (from illustGroup in db.IllustGroups.AsNoTracking()
                                        .Include(x => x.user)
                                        .Include(x => x.illusts)
                                    where illustGroup.fetched
                                       && !illustGroup.isCollection
                                       && illustGroup.user.name==queue.id
                                       && (!illustGroup.readed || illustGroup.fav)
                                    select illustGroup).ToList();
                foreach (var illustGroup in illustGroups)
                {
                    var exploreFile = new ExplorerFile(illustGroup, download_dir_tmp);
                    result.Add(exploreFile);
                }
            }
            result.RemoveAll(x => x.validPageCount() == 0);
            if (queue.type == ExplorerQueue.QueueType.Fav)
                result = result.OrderBy(x => ((ExplorerFile)x).illustGroup.user.displayText)
                    .ThenBy(x => ((ExplorerFile)x).illustGroup.Id).ToList();
            else
                result.Sort((l, r) =>l.title.CompareTo(r.title));
            return result;
        }
        //type只影响illust的下载地址，不取下载地址时可以用任意type
        //参考reader.js
        private async Task<string> FetchJSByIllustGroupId(int illustGroupId,string type="webp")
        {
            var galleryInfoJS = await HttpGet($"{tmpUrlLtn}/galleries/{illustGroupId}.js");
            var ggJS = await HttpGet($"{tmpUrlLtn}/gg.js");
            if (string.IsNullOrEmpty(galleryInfoJS) || string.IsNullOrEmpty(ggJS))
            {
                LogError($"Fetch IllustGroup Failed:{illustGroupId}");
                return "";
            }
            //注意顺序。要用\n隔开
            //有些图有avif格式的缩略图，如果hasavif为真，会优先使用type=avif的地址，在页面上按w切换原图和avif格式
            //如无意外直接使用webp
            return galleryInfoJS + "\n" + commonjs + "\n" + ggJS + "\n" + string.Format(myjs, type);
        }
        //获取illustGroup详细信息
        private async Task FetchIllustGroupById(IllustGroup illustGroup)
        {
            var groupJS = await FetchJSByIllustGroupId(illustGroup.Id);
            if (string.IsNullOrEmpty(groupJS))
                return;
            if (illustGroup.illusts is null)
            {
                // Should never hit
                LogError($"illustGroup.illusts{illustGroup.Id} is null.");
                throw new Exception("Unexpected");
            }
            using (var engine=new V8ScriptEngine())
            {
                engine.Execute(groupJS);
                //仅检查新图组，复用原有详情请求；旧图组不受限制。
                if (illustGroup.languageCheckState == LanguageCheckState.Pending)
                {
                    var language = JObject.Parse((string)engine.Evaluate("JSON.stringify({language:galleryinfo.language})"))["language"];
                    //明确的null表示未标注语言；字段缺失或异常值不能视作无语言。
                    if (language is null || (language.Type != JTokenType.Null &&
                        (language.Type != JTokenType.String || string.IsNullOrWhiteSpace(language.Value<string>()))))
                    {
                        LogError($"Unknown IllustGroup language:{illustGroup.Id}");
                        return;
                    }
                    if (language.Type != JTokenType.Null && language.Value<string>() is not
                        ("chinese" or "japanese" or "english" or "textless narrative"))
                    {
                        illustGroup.languageCheckState = LanguageCheckState.Excluded;
                        await database.SaveChangesAsync();
                        Log($"Skip IllustGroup:{illustGroup.Id}, language:{language.Value<string>()}");
                        return;
                    }
                }
                //illustGroup有tag，但是既然不做随机浏览队列，tag并没有用处
                var hashs = engine.Script.myhash;
                illustGroup.title = engine.Script.mytitle;
                illustGroup.isCollection = engine.Script.myartists.length > 5;
                var hashes = new List<string>();
                for (var i = 0; i < hashs.length; ++i)
                    hashes.Add(hashs[i] as string);
                //批量查重；已有未排除的最早记录保留，全部排除的hash不自动恢复。
                var existingIllusts = await database.Illusts.Where(x => hashes.Contains(x.hash))
                    .Select(x => new { x.Id, x.hash, x.excluded }).ToListAsync();
                var owners = existingIllusts.GroupBy(x => x.hash).ToDictionary(x => x.Key,
                    x => x.Where(y => !y.excluded).Select(y => y.Id).DefaultIfEmpty(0).Min());
                var oldIllusts = illustGroup.illusts.ToDictionary(x => (x.index, x.hash));
                var seenHashes = new HashSet<string>();
                for (var i = 0; i < hashes.Count; ++i)
                {
                    if (!oldIllusts.Remove((i, hashes[i]), out var illust))
                    {
                        illust = new Illust();
                        //url随时间变化，下载时再计算
                        illust.hash = hashes[i];
                        illust.index = i;//保留原页号，排除的图片也保留记录
                        illust.fileName = $"{illustGroup.Id}_{i:000}";
                        illustGroup.illusts.Add(illust);
                    }
                    if (owners.TryGetValue(illust.hash, out var ownerId))
                        illust.excluded |= illust.Id == 0 || illust.Id != ownerId;
                    else
                        illust.excluded |= !seenHashes.Add(illust.hash);
                }
                foreach (var illust in oldIllusts.Values)
                {
                    database.Illusts.Remove(illust);
                    illustGroup.illusts.Remove(illust);
                }
            }
            illustGroup.fetched = true;
            illustGroup.languageCheckState = LanguageCheckState.Allowed;
            await database.SaveChangesAsync();
            Log($"Fetch IllustGroup Done:{illustGroup.Id} {illustGroup.title}");
        }
        //FetchUser
        private async Task<List<string>> FetchUserIDsByIllustGroupID(int id)
        {
            var ret=new List<string>(); 
            var groupJS = await FetchJSByIllustGroupId(id);
            if (string.IsNullOrEmpty(groupJS))
                return ret;
            using (var engine = new V8ScriptEngine())
            {
                engine.Execute(groupJS);
                var users = engine.Script.myartists;
                for (var i = 0; i < users.length; ++i)
                    ret.Add(users[i] as string);
            }
            return ret;
        }
        //获取作品列表
        private async Task FetchUserAndIllustGroups()
        {
            //注意linq语句产生的Iqueryable不是立即返回，而是一直占用连接,此期间无法进行其它查询
            //加上ToList令查询完成后再执行循环
            //获取follow/queue作者的作品
            // 增加延迟看能不能解决fetch失败的问题
            foreach (var illustGroup in (from illustGroup in database.IllustGroups
                                             .Include(x => x.illusts)
                                         where illustGroup.fetched == false && illustGroup.user.followStatus != UserFollowQueueStatus.None
                                            && illustGroup.languageCheckState != LanguageCheckState.Excluded
                                         select illustGroup).ToList())
            {
                await FetchIllustGroupById(illustGroup);
            }
            foreach (var user in (from user in database.Users
                                  where user.followStatus != UserFollowQueueStatus.None
                                  select user).ToList())
            {
                await FetchIllustGroupListByUser(user);
            }
            Log("Fetch User Done");
        }
        //获取该user的作品id并插入数据库
        public async Task FetchIllustGroupListByUser(User user)
        {
            /*
             * https://ltn.hitomi.la/artist/muk-all.nozomi 返回二进制作品ID，在 https://ltn.hitomi.la/galleryblock.js 中解析（以nozomiextension(值=.nozomi)为关键字搜索找到对应代码）：
            var xhr = new XMLHttpRequest();
            xhr.open('GET', nozomi_address);
            xhr.responseType = 'arraybuffer';
            xhr.setRequestHeader('Range', 'bytes=' + start_byte.toString() + '-' + end_byte.toString());
            xhr.onreadystatechange = function (oEvent) {
                if (xhr.readyState === 4) {
                    if (xhr.status === 200 || xhr.status === 206) {
                        var arrayBuffer = xhr.response; // Note: not oReq.responseText
                        if (arrayBuffer) {
                            var view = new DataView(arrayBuffer);
                            var total = view.byteLength / 4;
                            for (var i = 0; i < total; i++) {
                                nozomi.push(view.getInt32(i * 4, false ));
            }
            total_items = parseInt(xhr.getResponseHeader("Content-Range").replace(/^[Bb] ytes \d+-\d+\//, '')) / 4;
            put_results_on_page();
                }
            }
            }
            一次性返回所有作品的id，每4个字节是一个整型ID(注意大小头,需要reverse)，没有多余数据
            Content-Range:bytes 200-299/840表示一共有840字节(即210个作品)，当前页显示第200-299字节代表的作品，但是全部840字节都在Response中
             */
            var illustGroupIds =new HashSet<int>();
            if(user.illustGroups is not null)
                illustGroupIds=user.illustGroups.Select(x => x.Id).ToHashSet();
            var list_binary = await HttpGetBinary($"{tmpUrlLtn}/artist/{user.name}-all.nozomi");
            if (list_binary is null)
            {
                LogError($"Fail to fetch user {user.name}");
                return;
            }
            list_binary = list_binary.Reverse().ToArray();
            for (int i = 0; i < list_binary.Length; i += 4)
            {
                var id = System.BitConverter.ToInt32(list_binary, i);
                if (!illustGroupIds.Contains(id))
                {
                    var illustGroup = database.IllustGroups.Where(x=>x.Id == id).FirstOrDefault();
                    if (illustGroup is null)
                    {
                        illustGroup = new IllustGroup();
                        illustGroup.Id = id;
                        illustGroup.illusts = new List<Illust>();
                        illustGroup.user = user;
                        database.IllustGroups.Add(illustGroup);
                    }
                }
            }
            await database.SaveChangesAsync();
        }
        public override BaseUser GetUserById(string id)
        {
            using var db = NewDbContext(true);
            return db.Users.AsNoTracking().Where(x=>x.name==id).FirstOrDefault();
        }
        protected override async Task<IHasReadFav> FindWorkGroupByDbKey(string key)
        {
            if (!int.TryParse(key, out var groupId))
                return null;
            return await database.IllustGroups.FirstOrDefaultAsync(x => x.Id == groupId);
        }
        protected override async Task ApplyPendingUiOperation(PendingUiOperation operation)
        {
            switch (operation.Kind)
            {
                case PendingUiOperationKind.SetBookmarked:
                    {
                        var group = (IllustGroup)await FindWorkGroupByDbKey(operation.TargetKey);
                        if (group is null)
                            return;
                        group.fav = operation.Value != 0;
                        if (group.fav && group.downloadStatus == DownloadStatus.Deleted)
                            group.downloadStatus = DownloadStatus.Downloading;
                        return;
                    }
                case PendingUiOperationKind.ResetPageExclusions:
                    {
                        if (await FindWorkGroupByDbKey(operation.TargetKey) is IllustGroup group)
                        {
                            foreach (var page in group.illusts)
                                page.excluded = false;
                            group.downloadStatus = DownloadStatus.Downloading;
                        }
                        return;
                    }
                case PendingUiOperationKind.SetPageExcluded:
                    if (int.TryParse(operation.TargetKey, out var illustId))
                    {
                        var illust = await database.Illusts.FirstOrDefaultAsync(x => x.Id == illustId);
                        if (illust is not null)
                            illust.excluded = operation.Value != 0;
                    }
                    return;
                case PendingUiOperationKind.SetUserFollowOrQueue:
                    var user = await database.Users.FirstOrDefaultAsync(x => x.name == operation.TargetKey);
                    if (user is null)
                    {
                        user = new User(operation.TargetKey)
                        {
                            displayId = operation.TargetKey,
                            displayText = operation.TargetKey.ReplaceInvalidCharInFilenameWithReturnValue()
                        };
                        database.Users.Add(user);
                    }
                    user.followStatus = (UserFollowQueueStatus)operation.Value;
                    return;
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
        public async Task<byte[]> HttpGetBinary(string url)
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
                        return await response.Content.ReadAsByteArrayAsync();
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
        static public void CheckStatusCode(HttpResponseMessage response)
        {
            if (!response.IsSuccessStatusCode)
                throw new Exception("HTTP Not Success");
        }
        public override bool ListenerUtil_IsValidUrl(string url)
        {
            if (url.StartsWith("https://hitomi.la/"))
                return true;
            return false;
        }
        public override async Task<bool> ListenerUtil_FollowUser(string url)
        {
            if (url.StartsWith("https://hitomi.la/manga/")||url.StartsWith("https://hitomi.la/doujinshi/")||
                url.StartsWith("https://hitomi.la/cg/")||url.StartsWith("https://hitomi.la/imageset/"))
            {
                var regex = new Regex("https://hitomi.la/(manga|doujinshi|cg|imageset)/.*-([0-9]+).html");
                var results = regex.Match(url).Groups;
                if (results.Count > 1)
                {
                    var id = Int32.Parse(results[2].Value);
                    var users = await FetchUserIDsByIllustGroupID(id);
                    if (users.Count > 0)
                    {
                        foreach (var user in users)
                            await AddQueuedUser(user);
                        return true;
                    }
                }
            }
            else if (url.StartsWith("https://hitomi.la/reader/"))
            {
                var regex = new Regex("https://hitomi.la/reader/([0-9]+).html");
                var results = regex.Match(url).Groups;
                if (results.Count > 1)
                {
                    var id = Int32.Parse(results[1].Value);
                    var users=await FetchUserIDsByIllustGroupID(id);
                    if(users.Count>0)
                    {
                        foreach (var user in users)
                            await AddQueuedUser(user);
                        return true;
                    }
                }
            }
            else if (url.StartsWith("https://hitomi.la/artist/"))
            {
                var regex = new Regex(@"^https://hitomi\.la/artist/([^/?#]+)-all\.html(?:[?#].*)?$");
                var results = regex.Match(url).Groups;
                if (results.Count > 1)
                {
                    var id = Uri.UnescapeDataString(results[1].Value);
                    return await AddQueuedUser(id);
                }
            }
            return false;
        }
        public async Task<bool> AddQueuedUser(string id)
        {
            using (var db = NewDbContext(true))
            {
                var user = db.Users.AsNoTracking().Where(x => x.name == id).FirstOrDefault();
                if (user is not null && user.followStatus != UserFollowQueueStatus.None)
                    return true;
            }
            await QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetUserFollowOrQueue,
                TargetKey = id,
                Value = (int)UserFollowQueueStatus.Queued
            });
            return true;
        }
    }
}
