ALTER TABLE `Users`
    MODIFY COLUMN followStatus ENUM('None','Queued','Followed','Preview') NOT NULL DEFAULT 'None';
