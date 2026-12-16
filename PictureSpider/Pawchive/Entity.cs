using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Security.Policy;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace PictureSpider.Pawchive
{
    public class PawchiveBaseWork: BaseWork {
        public int index { get; set; } = -1;//页号
        public virtual string GetLocalPath(string directory)
        {
            var path = Path.Combine(directory, TmpSubPath);
            return File.Exists(path) ? path : "";
        }
        // 表示交由外部程序管理，本程序只负责下载，用于非图片类型文件
        [NotMapped]
        public bool Dettached
        {
            get { return !Ext.IsImageExt(); }
        }
        // 对于Detach类型，用readed表示已经下载过至少一次
        [NotMapped]
        public bool DettachDownloaded
        {
            get { return readed; }
            set { readed = value; }
        }
    }
    //attachment没有id，用path+service确定
    [PrimaryKey(nameof(urlPath), nameof(service))]
    [Table("Works")]
    public class Work: PawchiveBaseWork
    {
        public string name { get; set; }//注意name可能是个文件名也可能是个带文件名的网址
        public string service { get; set; }//不确定service来自于coverGroup还是workGroup,需要存储一份
        [MaxLength(512)]
        public string urlPath { get; set; }//普通附件为远端路径，解压图片为外链和页号组成的唯一标识
        [NotMapped]
        public WorkGroup GetGroup
        {
            get=> workGroup??coverGroup;
        }
        [NotMapped]
        public override string Ext { get => Path.GetExtension(name ?? "").ToLower(); }//改成从name获取防止循环引用

        [NotMapped]
        public override string TmpSubPath
        {
            get
            {
                var group = GetGroup;
                // 视频类不通过此程序预览，需要用用户名作目录
                if(Ext.IsVideo())
                    return $"{group.user.id}_{Util.ReplaceInvalidCharInFilenameWithReturnValue(group.user.displayText)}/{service}_{group.parentId ?? group.id}_{index}_{Path.GetFileName(name)}";
                return $"{service}/{group.user.id}/{group.parentId ?? group.id}/{index}_{Path.GetFileName(name)}";
            }
        }
        [NotMapped]
        public override string FavSubPath
        {
            get
            {
                var group = GetGroup;
                if (group.user.AuthorStorageName != null)
                    return $"{group.user.AuthorStorageName}/pawchive/{service}/{group.user.id}/{group.parentId ?? group.id}/{index}_{Path.GetFileName(name)}";
                return $"{group.user.displayText}/{service}/{group.parentId ?? group.id}/{index}_{Path.GetFileName(name)}";
            }
        }

        [NotMapped]
        public bool DownloadPreview => Ext.IsImageExt() && GetGroup is { previewOnly: true, IsChild: false };
        [NotMapped]
        public string DownloadSubPath => DownloadPreview ? GetPreviewPath(TmpSubPath) : TmpSubPath;
        public static string GetPreviewPath(string path)
        {
            return Path.Combine(Path.GetDirectoryName(path), Path.GetFileNameWithoutExtension(path) + "_preview" + Path.GetExtension(path));
        }
        // 优先使用原图，原图不存在时使用预览图。
        public override string GetLocalPath(string directory)
        {
            var path = base.GetLocalPath(directory);
            // TODO 优化，避免 entity 调用 File.Exists。
            if (path != "")
                return path;
            path = GetPreviewPath(Path.Combine(directory, TmpSubPath));
            return File.Exists(path) ? path : "";
        }
        [NotMapped]
        public override string DownloadURL => GetGroup is { IsChild: true, isNonImage: false } ? null
            : DownloadPreview ? $"https://img.{Server.baseHost}/thumbnail/data{urlPath}"
            : $"https://file.{Server.baseHost}/data{urlPath}?f={Uri.EscapeDataString(name)}";
        //由于Work通过cover和works分别关联到WorkGroup，需要手动指定哪个外键对应哪个关联关系
        [ForeignKey("workGroupid,workGroupuserservice")]
        public virtual WorkGroup workGroup { get; set; }
        [ForeignKey("coverGroupid,coverGroupuserservice")]
        [AllowNull]
        public virtual WorkGroup coverGroup { get; set; }
        public Work() { }
    }
    //desc中附带的外链
    //尚未实现
    [PrimaryKey(nameof(id), nameof(type))]
    [Table("ExternalWorks")]
    public class ExternalWork: PawchiveBaseWork
    {
        public enum ExternalWorkType
        {
            Mega=0,
            GoogleDrive=1,
            MegaFolderReference,
        }
        public string id { get; set; }
        public string name { get; set; }
        /*
        // 表示交由外部程序管理，本程序只负责下载，用于非图片类型文件
        [NotMapped]
        public bool Dettached
        {
            get { return !Ext.IsImageExt(); }
        }*/
        [NotMapped]
        public string service { get { return workGroup.service; } }
        public string url { get; set; }
        [Column(TypeName = "enum('Mega','GoogleDrive','MegaFolderReference')")]
        public ExternalWorkType type { get; set; }
        [NotMapped]
        public bool IsMegaImage => type == ExternalWorkType.Mega && Ext.IsImageExt();
        [NotMapped]
        public bool IsMegaFolderReference => type == ExternalWorkType.MegaFolderReference;

        [NotMapped]
        public override string Ext { get => Path.GetExtension(name ?? "").ToLower(); }//改成从name获取防止循环引用

        [NotMapped]
        public override string TmpSubPath
        {
            get
            {
                var group = workGroup.ParentGroup;
                if(Ext.IsVideo())//目前客户端不能浏览视频，所以尽量放在同一级目录以便使用外部目录浏览
                    return TmpVideoSubPath + Path.GetFileName(name);
                return $"{service}/{group.user.id}/{group.id}/{index}_{Path.GetFileName(name)}";
            }
        }
        // 直链视频和包内视频共用的相对路径前缀，文件名由调用处追加。
        internal string TmpVideoSubPath
        {
            get
            {
                var group = workGroup.ParentGroup;
                return $"{group.user.id}_{Util.ReplaceInvalidCharInFilenameWithReturnValue(group.user.displayText)}/{service}_{group.id}_{index}_";
            }
        }
        [NotMapped]
        public override string FavSubPath
        {
            get
            {
                if (workGroup.user.AuthorStorageName != null)
                    return $"{workGroup.user.AuthorStorageName}/pawchive/{service}/{workGroup.user.id}/{workGroup.parentId ?? workGroup.id}/{index}_{Path.GetFileName(name)}";
                var group = workGroup.ParentGroup;
                if(Ext.IsVideo())
                    return $"{group.user.displayText}/{service}_{group.id}_{index}_{Path.GetFileName(name)}";
                return $"{group.user.displayText}/{service}/{group.id}/{index}_{Path.GetFileName(name)}";
            }
        }
        [NotMapped]
        public override string DownloadURL => url;
        [NotMapped]
        public override Downloader.DownloaderType GetDownloader => type switch
        {
            ExternalWorkType.Mega => Downloader.DownloaderType.MegaDownloadQueue,
            ExternalWorkType.GoogleDrive => Downloader.DownloaderType.GoogleDriveDownloadQueue,
            _ => throw new NotSupportedException($"Unsupported external work type: {type}")
        };
        public virtual WorkGroup workGroup { get; set; }
    }
    [PrimaryKey(nameof(id), "userservice")]//userservice是自动生成的对user的外键
    [Table("WorkGroups")]
    public class WorkGroup : IHasReadFav, IHasDownloadStatus
    {
        public string id { get; set; }
        public string title { get; set; }
        [Column(TypeName = "enum('Pending','Skip','Downloading','Downloaded','Deleted')")]
        public DownloadStatus downloadStatus { get; set; } = DownloadStatus.Pending;
        public bool isNonImage { get; set; } = false;
        // 子组可以是非图片文件组，也可以是完整解压后生成的图片组。
        public string parentId { get; set; }
        public virtual WorkGroup parent { get; set; }
        public virtual ICollection<WorkGroup> children { get; set; } = new List<WorkGroup>();
        [NotMapped]
        public bool IsChild => parentId != null;
        [NotMapped]
        public WorkGroup ParentGroup => IsChild ? parent : this;
        // 子组沿用父帖标题；只匹配与字母、数字、下划线分隔的 WIP，忽略大小写。
        [NotMapped]
        public bool IsWip => Regex.IsMatch(ParentGroup.title ?? "", @"(?<![\p{L}\p{N}_])WIP(?![\p{L}\p{N}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        [NotMapped]
        public bool DettachDownloaded
        {
            get { return readed; }
            set { readed = value; }
        }
        [NotMapped]
        public string service { get { return user.service; }}
        public string desc { get; set; }
        public string embedUrl { get; set; }//例:patreon/user/3659577/post/55491373
        public bool readed { get; set; } = false;
        public bool fav { get; set; } = false;
        //已经fetch过
        public bool fetched { get; set; } = false;
        [Column(TypeName = "datetime(6)")]
        public DateTime? fetchedTime { get; set; }
        public DateTime? PublishedAt { get; set; }
        public bool previewOnly { get; set; } = false;//网站只有预览图，与本地下载完成状态无关

        [ForeignKey("userid,userservice")]
        public virtual User user { get; set; }
        public virtual Work cover { get; set; }
        public virtual ICollection<Work> works { get; set; } = new List<Work>();
        public virtual ICollection<ExternalWork> externalWorks { get; set; } = new List<ExternalWork>();

        private bool HasMegaImageSource => externalWorks.Any(x => x.IsMegaImage || x.IsMegaFolderReference);

        public IEnumerable<PawchiveBaseWork> GetImagePages()
        {
            var images = works.Where(x => x.Ext.IsImageExt());
            if (HasMegaImageSource)
                images = images.Where(x => x.urlPath == cover?.urlPath);
            return images.Cast<PawchiveBaseWork>().Concat(externalWorks.Where(x => x.IsMegaImage));
        }

        public IEnumerable<PawchiveBaseWork> GetShouldDownloadWorks()
        {
            bool megaImages = user.dowloadExternalWorks == User.DownloadExternalWorkType.MegaImages;
            bool attachmentImages = user.downloadAttachmentImages && !(megaImages && !IsChild && HasMegaImageSource);
            var selected = works.Where(work =>
                (user.downloadAttachmentVideos && work.Ext.IsVideo()) ||
                (user.downloadAttachmentArchiveImages && work.Ext.IsZip() && !work.excluded) ||
                ((IsChild && !isNonImage
                    ? work.urlPath.StartsWith("Attachment/", StringComparison.Ordinal) ? user.downloadAttachmentArchiveImages
                        : user.DownloadsExternalArchiveImages
                    : work.coverGroup == this ? user.downloadCover || fav : attachmentImages)
                    && work.Ext.IsImageExt())).Cast<PawchiveBaseWork>();
            if (megaImages)
                selected = selected.Concat(externalWorks.Where(x => x.type == ExternalWork.ExternalWorkType.Mega
                    && (x.Ext.IsImageExt() || x.Ext.IsZip()) && x.url != null));
            else if (user.dowloadExternalWorks != User.DownloadExternalWorkType.None)
                selected = selected.Concat(user.dowloadExternalWorks is User.DownloadExternalWorkType.GoogleDriveImageZip
                    or User.DownloadExternalWorkType.GoogleDriveMediaZip
                    ? externalWorks.Where(x => x.type == ExternalWork.ExternalWorkType.GoogleDrive && x.Ext == ".zip")
                    : externalWorks.Where(x => !x.IsMegaImage && !x.IsMegaFolderReference));
            return selected.Where(work => !fav || !work.excluded);
        }
    }
    [Table("Users")]
    [PrimaryKey(nameof(id), nameof(service))]
    [Index(nameof(AuthorStorageName))]
    public class User : BaseUserEx
    {
        public override string ModuleAbbreviation => "PW";
        public enum DownloadExternalWorkType
        {
            None=0,
            ExternalVideos=1,
            KeyZipMega=2,
            GoogleDriveImageZip=3,
            MegaImages,
            GoogleDriveMediaZip,
        }
        //注意此id为原网站id，不保证不同service无重复，也不能保证在int范围内
        //必须id+service才能确定一个作者,group和illust同理
        public string id { get;set; }
        public string service { get; set; }
        //public string relation_id { get; set; }//用途不明
        [MaxLength(128)]
        [MySqlCharSet("utf8mb4")]
        [MySqlCollation("utf8mb4_0900_as_ci")]
        public string AuthorStorageName { get; set; }
        public DownloadExternalWorkType dowloadExternalWorks { get; set; } = DownloadExternalWorkType.None;
        [NotMapped]
        public bool DownloadsExternalArchiveImages => dowloadExternalWorks is DownloadExternalWorkType.KeyZipMega
            or DownloadExternalWorkType.GoogleDriveImageZip or DownloadExternalWorkType.GoogleDriveMediaZip
            or DownloadExternalWorkType.MegaImages;
        //public bool dowloadCover { get; set; } = false;
        public bool downloadAttachmentVideos { get; set; } = false;
        public bool downloadAttachmentImages { get; set; } = true;
        public bool downloadAttachmentArchiveImages { get; set; } = false;
        [Column(TypeName = "enum('None','TitlePriority','ArchiveLanguageSuffix')")]
        public PostVersionRule postVersionRule { get; set; } = PostVersionRule.None;
        public bool downloadCover { get; set; } = true;//控制封面抓取和下载；已有收藏保留
        public bool dowloadEmbed { get; set; } = false;//未实现
        public DateTime fetchedTime { get; set; }//此时间以前的已经fetch过了

        [DbKey]
        [NotMapped]
        public string UserDbKey => $"{service}/{id}";

        //一对多外键，需要virtual ICollection
        public virtual ICollection<WorkGroup> workGroups { get; set; }

        public User() { }
    }
    public class ExplorerFile : ExplorerFileBaseEx
    {
        //基类中定义的属性在基类中修改，未定义的在illust中
        public WorkGroup illustGroup;
        public List<PawchiveBaseWork> sortedIllusts;
        public string download_dir_tmp;
        [DbKey]
        [NotMapped]
        public string WorkGroupDbKey => $"{illustGroup.service}/{illustGroup.id}";
        public ExplorerFile(WorkGroup _illustGroup, string _download_dir)
        {
            illustGroup = _illustGroup;
            download_dir_tmp = _download_dir;
            title = illustGroup.title;
            PublishedAt = illustGroup.PublishedAt;
            id = illustGroup.id.ToString();
            userId = illustGroup.user.DbKey;
            bookmarked = illustGroup.fav;
            readed = illustGroup.readed;
            sortedIllusts = illustGroup.GetImagePages().OrderBy(x => x.index).ToList();
            foreach (var work in sortedIllusts)
                if (work is Work attachment)
                    attachment.workGroup ??= illustGroup;
                else if (work is ExternalWork external)
                    external.workGroup ??= illustGroup;
        }
        public override string FilePath(int page)
        {
            return sortedIllusts[page].GetLocalPath(download_dir_tmp);
        }

        public override int pageCount() { return sortedIllusts.Count; }

        public override string WebsiteURL(int page) { return $"{Server.baseUrl}/{illustGroup.service}/user/{illustGroup.user.id}/post/{illustGroup.parentId ?? illustGroup.id}"; }

        public override int validPageCount() { return sortedIllusts.Count(x => !x.excluded); }

        public override bool isPageValid(int page) { return !sortedIllusts[page].excluded; }
        public override void switchPageValid(int page)
        {
            sortedIllusts[page].excluded = !sortedIllusts[page].excluded;
        }
        public override string GetPageDbKey(int page)
        {
            if (page < 0 || page >= sortedIllusts.Count)
                throw new ArgumentOutOfRangeException(nameof(page));
            return sortedIllusts[page] switch
            {
                Work work => $"Work|{work.service}|{work.urlPath}",
                ExternalWork work => $"ExternalWork|{(int)work.type}|{work.id}",
                _ => throw new NotSupportedException()
            };
        }
    }
    public class ExplorerExternalFile : ExplorerFileBaseEx
    {
        //基类中定义的属性在基类中修改，未定义的在illust中
        public WorkGroup illustGroup;
        public List<ExternalWork> sortedIllusts;
        public string download_dir_tmp;
        [DbKey]
        [NotMapped]
        public string WorkGroupDbKey => $"{illustGroup.service}/{illustGroup.id}";
        public ExplorerExternalFile(WorkGroup _illustGroup, string _download_dir)
        {
            illustGroup = _illustGroup;
            download_dir_tmp = _download_dir;
            title = illustGroup.title;
            id = illustGroup.id.ToString();
            userId = illustGroup.user.DbKey;
            bookmarked = illustGroup.fav;
            readed = illustGroup.readed;
            sortedIllusts = illustGroup.externalWorks.Where(x => x.Ext.IsImageExt()).ToList();
            foreach (var work in sortedIllusts)
                work.workGroup ??= illustGroup;
            sortedIllusts.Sort((x, y) => x.index.CompareTo(y.index));
        }
        public override string FilePath(int page)
        {
            //TODO
            return Path.Combine(download_dir_tmp, sortedIllusts[page].name);
        }

        public override int pageCount() { return sortedIllusts.Count; }

        public override string WebsiteURL(int page) { return $"{Server.baseUrl}/{illustGroup.service}/user/{illustGroup.user.id}/post/{illustGroup.parentId ?? illustGroup.id}"; }

        public override int validPageCount() { return sortedIllusts.Count(x => !x.excluded); }

        public override bool isPageValid(int page) { return !sortedIllusts[page].excluded; }
        public override void switchPageValid(int page)
        {
            sortedIllusts[page].excluded = !sortedIllusts[page].excluded;
        }
        public override string GetPageDbKey(int page)
        {
            if (page < 0 || page >= sortedIllusts.Count)
                throw new ArgumentOutOfRangeException(nameof(page));
            return $"ExternalWork|{(int)sortedIllusts[page].type}|{sortedIllusts[page].id}";
        }
    }
}
