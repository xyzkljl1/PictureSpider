ALTER TABLE `Users`
    MODIFY COLUMN postVersionRule ENUM('None','TitlePriority','ArchiveLanguageSuffix') NOT NULL DEFAULT 'None';
