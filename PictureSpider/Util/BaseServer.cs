using Fizzler;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Windows.Web.AtomPub;

namespace PictureSpider
{
    public abstract class BaseServer
    {
        protected string download_dir_unified_fav;
        protected BaseServer(Config config)
        {
            download_dir_unified_fav = Path.GetFullPath(config.AuthorHubFavDir);
        }
        protected bool tripleBookmarkState = false;//如果为否则bookmark只有是否两种状态，bookmarkPrivate无效
        public string logPrefix
        {
            get { return _logPrefix; }
            set
            {
                if (usedLogPrefix.Contains(value))
                {
                    LogError("Log Prefix is already Used!");
                    throw new InvalidOperationException("Log Prefix is used");
                }
                usedLogPrefix.Remove(_logPrefix);
                _logPrefix = value;
                usedLogPrefix.Add(_logPrefix);
            }
        }
        private string _logPrefix;
        //Init应当在构建之后，使用之前，在主线程(UI线程)中调用并等待完成
        public virtual Task Init() { return Task.CompletedTask; }
        public int PendingDownloadCount { get; protected set; }
        //获得所有浏览队列的列表
#pragma warning disable CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        public async virtual Task<List<ExplorerQueue>> GetExplorerQueues() { return new List<ExplorerQueue>();}
                              //获得一个队列中的所有文件
        public async virtual Task<List<ExplorerFileBase>> GetExplorerQueueItems(ExplorerQueue queue) { return new List<ExplorerFileBase>(); }
#pragma warning restore CS1998
        static protected HashSet<string> usedLogPrefix = new HashSet<string>();
        //默认切到下一组
        public virtual void ExplorerQueueSwitchVertical(List<ExplorerFileBase> file_list,bool manually,int offset,
                                                        int cur_index,int cur_sub_index,bool to_end ,
                                                        out int new_index,out int new_sub_index)
        {
            new_index = -1;
            new_sub_index = -1;
            if (Math.Abs(offset) > 1) throw new NotImplementedException("");
            new_index = cur_index + offset;
            if (new_index >= 0 && new_index < file_list.Count)
            {
                if (to_end)//找到最前/最后一个valid的page
                {
                    for (new_sub_index = file_list[new_index].pageCount() - 1;
                            new_sub_index >= 0 && new_sub_index < file_list[new_index].pageCount();
                            new_sub_index--)
                        if (file_list[new_index].isPageValid(new_sub_index))
                            return;
                }
                else
                {
                    for (new_sub_index = 0;
                            new_sub_index >= 0 && new_sub_index < file_list[new_index].pageCount();
                            new_sub_index++)
                        if (file_list[new_index].isPageValid(new_sub_index))
                            return;
                }
            }
            new_index = -1;
            new_sub_index = -1;
        }
        public virtual Task SwitchBookmark(ExplorerFileBase file, int page)
        {
            if (tripleBookmarkState)
            {
                if (!file.bookmarked)//未收藏->私密收藏
                    file.bookmarked = file.bookmarkPrivate = true;
                else if (file.bookmarkPrivate)//私密收藏->公开收藏
                    file.bookmarkPrivate = false;
                else//公开收藏->未收藏
                    file.bookmarked = false;
            }
            else
                file.bookmarked = !file.bookmarked;
            return SetBookmarked(file);
        }
        //page为-1表示处理整个图组；指定页号时，是否按单页处理由模块决定。
        public virtual async Task SwitchReaded(ExplorerFileBase file, int page)
        {
            if (!file.bookmarked && !file.readed)
            {
                file.readed = true;
                await SetReaded(file);
            }
        }
        public virtual Task SwitchBookmarkEach(ExplorerFileBase file, int page)
        {
            file.switchPageValid(page);
            return SetBookmarkEach(file, page);
        }
        public virtual async Task<bool> ResetPageExclusions(ExplorerFileBase file)
        {
            for (int page = 0; page < file.pageCount(); page++)
                if (!file.isPageValid(page))
                    await SwitchBookmarkEach(file, page);
            return true;
        }
        protected virtual Task SetReaded(ExplorerFileBase file) { return Task.CompletedTask; }
        protected virtual Task SetBookmarked(ExplorerFileBase file) { return Task.CompletedTask; }
        protected virtual Task SetBookmarkEach(ExplorerFileBase file, int page) { return Task.CompletedTask; }
        public virtual BaseUser GetUserById(string id) { return null; }
        public virtual Task SetUserFollowOrQueue(BaseUser user) { return Task.CompletedTask; }
        public virtual Dictionary<string, TagStatus> GetAllTagsStatus() { return new Dictionary<string, TagStatus>(); }
        public virtual Dictionary<string, string> GetAllTagsDesc() { return new Dictionary<string, string>(); }
        public virtual Task UpdateTagStatus(string tag,TagStatus status) { return Task.CompletedTask; }
        // 联合队列通过当前图片确定操作上下文，普通模块沿用原有接口。
        public virtual BaseUser GetUserById(string id, ExplorerFileBase file) { return GetUserById(id); }
        public virtual Dictionary<string, TagStatus> GetAllTagsStatus(ExplorerFileBase file) { return GetAllTagsStatus(); }
        public virtual Dictionary<string, string> GetAllTagsDesc(ExplorerFileBase file) { return GetAllTagsDesc(); }
        public virtual Task UpdateTagStatus(string tag, TagStatus status, ExplorerFileBase file) { return UpdateTagStatus(tag, status); }
        public virtual void Log(string text)
        {
            Console.WriteLine($"{logPrefix} {DateTime.Now.ToString("MM/dd-HH:mm:ss")} {text}");
        }
        public virtual void LogError(string text)
        {
            Console.Error.WriteLine($"ERROR {logPrefix} {DateTime.Now.ToString("MM/dd-HH:mm:ss")} {text}");
        }
        //以下是给listenerServer调用的部分
        public virtual bool ListenerUtil_IsValidUrl(string url) { return false; }
#pragma warning disable CS1998 // 异步方法缺少 "await" 运算符，将以同步方式运行
        public async virtual Task<bool> ListenerUtil_FollowUser(string url) { return false; }
#pragma warning restore CS1998
        public virtual Task ListenerUtil_SetCookie(string cookie, string userAgent) { return Task.CompletedTask; }

        //File操作，因为需要Log，放到baseserver里
        public int DeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                    return 1;
                }
            }
            catch (Exception ex)
            {
                Log($"Fail to delete {path}:{ex.Message}");
            }
            return 0;
        }
        public int CopyFile(string src,string dest)
        {
            if (!File.Exists(src))
                return 0;
            var tmp = src + ".copying";
            try
            {
                if(!Directory.Exists(Path.GetDirectoryName(dest)))
                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                File.Copy(src, tmp, true);
                File.Move(tmp, dest, true);
                return 1;
            }
            catch (Exception ex)
            {
                Log($"Fail to copy {src} to {dest}:{ex.Message}");
            }
            finally
            {
                DeleteFile(tmp);
            }
            return 0;
        }
    }
}
