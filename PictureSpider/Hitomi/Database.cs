using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore.Proxies;
// see BaseBackgroundEFDatabase
namespace PictureSpider.Hitomi
{
    public class Database : BaseBackgroundEFDatabase
    {
        protected override void OnConfiguring(DbContextOptionsBuilder builder)
        {
            base.OnConfiguring(builder);
            new MySqlDbContextOptionsBuilder(builder).EnableIndexOptimizedBooleanColumns();
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            //级联删除
            modelBuilder
                .Entity<Illust>()
                .HasOne(e => e.illustGroup)
                .WithMany(e => e.illusts)
                .OnDelete(DeleteBehavior.Cascade);
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<User>().Property(x => x.followStatus).HasDefaultValue(UserFollowQueueStatus.None);
            modelBuilder.Entity<IllustGroup>().Property(x => x.downloadStatus)
                .HasConversion<string>().HasDefaultValue(DownloadStatus.Downloading);
            modelBuilder.Entity<IllustGroup>().Property(x => x.languageCheckState)
                .HasConversion<string>().HasDefaultValue(LanguageCheckState.Allowed);
        }
        public DbSet<Illust> Illusts { get; set; }
        public DbSet<IllustGroup> IllustGroups { get; set; }
        public DbSet<User> Users { get; set; }
    }
}
