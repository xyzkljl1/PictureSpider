ALTER TABLE PendingUiOperations
    MODIFY COLUMN Kind ENUM('SetReaded','SetBookmarked','SetPageExcluded','SetUserFollowOrQueue','AddQueuedUser','SetTagStatus','SetLoginInfo','ResetPageExclusions') CHARACTER SET utf8mb4 COLLATE utf8mb4_bin NOT NULL;
