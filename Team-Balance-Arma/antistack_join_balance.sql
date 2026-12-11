CREATE TABLE IF NOT EXISTS antistack_join_balance (
    id TINYINT UNSIGNED NOT NULL PRIMARY KEY,
    required_side TINYINT NOT NULL,
    skill_minute_gap DECIMAL(20, 6) NOT NULL,
    skill_adjustment DECIMAL(20, 6) NOT NULL,
    west_effective_skill DECIMAL(20, 6) NOT NULL,
    east_effective_skill DECIMAL(20, 6) NOT NULL,
    sampled_at_utc DATETIME NOT NULL
) ENGINE=InnoDB;
