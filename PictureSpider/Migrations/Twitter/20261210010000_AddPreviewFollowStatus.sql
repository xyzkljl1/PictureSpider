ALTER TABLE `user`
    MODIFY COLUMN followStatus ENUM('None','Queued','Followed','Preview') NOT NULL DEFAULT 'None';
