CREATE TABLE IF NOT EXISTS antistack_diagnostics (
    id TINYINT UNSIGNED NOT NULL PRIMARY KEY,
    required_side TINYINT UNSIGNED NOT NULL,
    west_players SMALLINT UNSIGNED NOT NULL,
    east_players SMALLINT UNSIGNED NOT NULL,
    west_raw_skill DECIMAL(20, 6) NOT NULL,
    east_raw_skill DECIMAL(20, 6) NOT NULL,
    west_effective_skill DECIMAL(20, 6) NOT NULL,
    east_effective_skill DECIMAL(20, 6) NOT NULL,
    skill_minute_gap DECIMAL(20, 6) NOT NULL,
    signed_adjustment DECIMAL(20, 6) NOT NULL,
    skill_minute_weight DECIMAL(20, 8) NOT NULL,
    headcount_modifier DECIMAL(20, 8) NOT NULL,
    recommendation_queued TINYINT UNSIGNED NOT NULL,
    sampled_at_utc DATETIME NULL
) ENGINE=InnoDB;
