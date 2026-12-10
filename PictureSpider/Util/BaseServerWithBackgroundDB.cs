using Microsoft.EntityFrameworkCore;
using System.Collections.Generic;
using System;
using System.Linq;
using System.Threading.Tasks;

namespace PictureSpider
{
    /*
     * 所有UI/Listener操作使用临时数据库，不立刻执行修改而是将指令存入数据库的PendingUiOperations表中，后台线程定期检查并执行这些指令
     * 只有后台线程会修改数据，保证串行，后台线程执行定期任务和UI发过来的指令
     * 通过保证不追踪PendingUiOperations实体并且后台执行ChangeTracker.Clear()，确保后台能获得最新的PendingUiOperations数据
     * 这是为了保证数据库操作串行，后台总能获得最新的数据，且不阻塞UI。
     */
    public abstract class BaseServerWithBackgroundDB<DatabaseType> : BaseServerWithDB<DatabaseType>
        where DatabaseType : BaseBackgroundEFDatabase, new()
    {
        protected override DatabaseType database => databaseSchedule;

        protected BaseServerWithBackgroundDB(Config config, string connStr = "") : base(config, connStr)
        {
        }

        protected async Task QueuePendingUiOperation(PendingUiOperation operation)
        {
            operation.CreatedAt = DateTime.UtcNow;
            using var db = NewDbContext();
            db.PendingUiOperations.Add(operation);
            await db.SaveChangesAsync();
        }

        public override Task SetUserFollowOrQueue(BaseUser user)
        {
            var userEx = (BaseUserEx)user;
            return QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetUserFollowOrQueue,
                TargetKey = userEx.DbKey,
                Value = (int)userEx.FollowQueueStatus
            });
        }
        protected override Task SetReaded(ExplorerFileBase file)
        {
            var fileEx = (ExplorerFileBaseEx)file;
            return QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetReaded,
                TargetKey = fileEx.DbKey,
                Value = fileEx.readed ? 1 : 0
            });
        }

        protected override Task SetBookmarked(ExplorerFileBase file)
        {
            var fileEx = (ExplorerFileBaseEx)file;
            return QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetBookmarked,
                TargetKey = fileEx.DbKey,
                Value = fileEx.bookmarked ? 1 : 0
            });
        }

        protected override Task SetBookmarkEach(ExplorerFileBase file, int page)
        {
            var fileEx = (ExplorerFileBaseEx)file;
            if (page < 0 || page >= fileEx.pageCount())
                return Task.CompletedTask;
            var excluded = !fileEx.isPageValid(page);
            return QueuePendingUiOperation(new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetPageExcluded,
                TargetKey = fileEx.GetPageDbKey(page),
                Value = excluded ? 1 : 0
            });
        }
        public override async Task<bool> ResetPageExclusions(ExplorerFileBase file)
        {
            var pages = Enumerable.Range(0, file.pageCount()).Where(page => !file.isPageValid(page)).ToList();
            if (pages.Count == 0)
                return true;
            var fileEx = (ExplorerFileBaseEx)file;
            using var db = NewDbContext();
            db.PendingUiOperations.AddRange(pages.Select(page => new PendingUiOperation
            {
                Kind = PendingUiOperationKind.SetPageExcluded,
                TargetKey = fileEx.GetPageDbKey(page),
                Value = 0
            }));
            try
            {
                await db.SaveChangesAsync();
            }
            catch (Exception ex) when (ex is DbUpdateException or System.Data.Common.DbException)
            {
                LogError($"ResetPageExclusions {fileEx.DbKey}: {ex.GetBaseException().Message}");
                return false;
            }
            foreach (int page in pages)
                file.ClearPageExclusion(page);
            return true;
        }

        protected virtual TimeSpan PendingOperationInterval => TimeSpan.FromSeconds(5);

        protected async Task RunPendingAndScheduleLoop(Func<Task> runPendingStep,
            Func<Task> runScheduleStep,
            TimeSpan scheduleInterval,
            bool enableScheduleTasks)
        {
            var nextScheduleTime = DateTime.MinValue;
            while (true)
            {
                await runPendingStep();
                if (enableScheduleTasks && DateTime.Now >= nextScheduleTime)
                {
                    await runScheduleStep();
                    nextScheduleTime = DateTime.Now + scheduleInterval;
                }
                await Task.Delay(PendingOperationInterval);
            }
        }
        protected async Task ApplyPendingUiOperations()
        {
            while (true)
            {
                var operations = await database.PendingUiOperations
                    .OrderBy(x => x.Id)
                    .Take(1000)
                    .ToListAsync();
                if (operations.Count == 0)
                    return;

                foreach (var operation in operations)
                    await ApplyPendingUiOperation(operation);
                database.PendingUiOperations.RemoveRange(operations);
                await database.SaveChangesAsync();
                database.ChangeTracker.Clear();
                if (operations.Count < 1000)
                    return;
            }
        }

        protected abstract Task<IHasReadFav> FindWorkGroupByDbKey(string key);

        protected virtual async Task ApplyPendingUiOperation(PendingUiOperation operation)
        {
            if (operation.Kind != PendingUiOperationKind.SetReaded &&
                operation.Kind != PendingUiOperationKind.SetBookmarked)
                return;

            var group = await FindWorkGroupByDbKey(operation.TargetKey);
            if (group is null)
                return;

            if (operation.Kind == PendingUiOperationKind.SetReaded)
                group.readed = operation.Value != 0;
            else
                group.fav = operation.Value != 0;
        }
    }
}
