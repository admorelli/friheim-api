-- Public guild rankings (2027-01-01). Apply per realm database,
-- replacing <realm_db> and the user with that realm's
-- least-privilege API login. Not applied by the API branch.
--
-- WoE/MVP/founding read existing rAthena tables (guild,
-- guild_member, guild_castle, char.guild_id, mvplog). rAthena
-- keeps no per-guild Battlegrounds score, so one minimal table:
-- the game server writes points/wins/losses, the API only reads.
-- Cosmetic only: scores grant no stats, items or currency.
CREATE TABLE IF NOT EXISTS <realm_db>.friheim_guild_score (
  guild_id INT UNSIGNED NOT NULL,
  category VARCHAR(16) NOT NULL DEFAULT 'bg',
  points BIGINT NOT NULL DEFAULT 0,
  wins INT UNSIGNED NOT NULL DEFAULT 0,
  losses INT UNSIGNED NOT NULL DEFAULT 0,
  updated_at INT UNSIGNED NOT NULL DEFAULT 0,
  PRIMARY KEY (guild_id, category),
  KEY idx_guild_score_rank (category, points)
) ENGINE=InnoDB;

-- Column-scoped reads for the public endpoint: guild identity and
-- aggregates only, never messages/emblems/storage/member lists.
GRANT SELECT (guild_id, name, master, guild_lv)
  ON <realm_db>.guild TO 'friheim_panel'@'%';
GRANT SELECT (guild_id, char_id)
  ON <realm_db>.guild_member TO 'friheim_panel'@'%';
GRANT SELECT (castle_id, guild_id, economy, defense)
  ON <realm_db>.guild_castle TO 'friheim_panel'@'%';
GRANT SELECT (char_id, guild_id)
  ON <realm_db>.`char` TO 'friheim_panel'@'%';
-- mvplog may live in a separate log database; grant there and
-- point the realm login at it, or the MVP category honestly
-- reports available=false.
GRANT SELECT (kill_char_id, monster_id)
  ON <realm_db>.mvplog TO 'friheim_panel'@'%';
GRANT SELECT ON <realm_db>.friheim_guild_score TO 'friheim_panel'@'%';
FLUSH PRIVILEGES;
