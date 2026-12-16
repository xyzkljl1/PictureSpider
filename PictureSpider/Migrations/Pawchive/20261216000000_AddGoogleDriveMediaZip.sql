ALTER TABLE `pawchive`.`Users` MODIFY COLUMN `dowloadExternalWorks`
    ENUM('None','ExternalVideos','KeyZipMega','GoogleDriveImageZip','MegaImages','GoogleDriveMediaZip') NOT NULL DEFAULT 'None';
