-- Throwaway test database ONLY: proves the API reads player counts
-- with a SELECT-only user while the site container cannot reach the DB.
-- Passwords come from compose environment (.env, never committed).
CREATE DATABASE IF NOT EXISTS ragnarok;
USE ragnarok;
CREATE TABLE IF NOT EXISTS `char` (
  char_id INT PRIMARY KEY,
  name VARCHAR(30) NOT NULL,
  online TINYINT NOT NULL DEFAULT 0
);
INSERT INTO `char` (char_id, name, online) VALUES
  (150000, 'TesterOne', 1), (150001, 'TesterTwo', 1), (150002, 'Offline', 0)
ON DUPLICATE KEY UPDATE online = VALUES(online);

-- Panel read-only MVP proof (throwaway DB only). Separate test
-- accounts, never Allan's. paneltest already migrated to Argon2id
-- (password "panel-test-pass", hash by libargon2); legacytest still
-- has a plain-text user_pass to prove first-login migration.
ALTER TABLE `char`
  ADD COLUMN IF NOT EXISTS account_id INT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS char_num INT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS class INT NOT NULL DEFAULT 0,
  ADD COLUMN IF NOT EXISTS base_level INT NOT NULL DEFAULT 1,
  ADD COLUMN IF NOT EXISTS job_level INT NOT NULL DEFAULT 1,
  ADD COLUMN IF NOT EXISTS last_map VARCHAR(32) NOT NULL DEFAULT '';
CREATE TABLE IF NOT EXISTS login (
  account_id INT PRIMARY KEY AUTO_INCREMENT,
  userid VARCHAR(23) NOT NULL,
  user_pass VARCHAR(32) NOT NULL DEFAULT '',
  sex VARCHAR(1) NOT NULL DEFAULT 'M',
  email VARCHAR(40) NOT NULL DEFAULT '',
  group_id INT NOT NULL DEFAULT 0,
  state INT NOT NULL DEFAULT 0,
  logincount INT NOT NULL DEFAULT 0,
  lastlogin DATETIME NULL
);
INSERT INTO login (account_id, userid, user_pass, email, logincount) VALUES
  (2000001, 'paneltest', '', 'paneltest@example.invalid', 3),
  (2000002, 'legacytest', 'legacy-pass-123', 'legacy@example.invalid', 1)
ON DUPLICATE KEY UPDATE userid = VALUES(userid);
CREATE TABLE IF NOT EXISTS friheim_account_auth (
  account_id BIGINT NOT NULL PRIMARY KEY,
  password_hash VARCHAR(255) NOT NULL,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
);
INSERT INTO friheim_account_auth (account_id, password_hash) VALUES
  (2000001, '$argon2id$v=19$m=19456,t=2,p=1$AAECAwQFBgcICQoLDA0ODw$F4XwW7THYmBobg3Ie30N9dKOanCcKAqjPU6/ox2KA3M')
ON DUPLICATE KEY UPDATE password_hash = VALUES(password_hash);
CREATE TABLE IF NOT EXISTS friheim_panel_session (
  token_hash CHAR(64) NOT NULL PRIMARY KEY,
  account_id BIGINT NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  expires_at TIMESTAMP NOT NULL,
  ip VARCHAR(64) NOT NULL DEFAULT '',
  user_agent VARCHAR(255) NOT NULL DEFAULT ''
);
CREATE TABLE IF NOT EXISTS friheim_panel_audit (
  id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  account_id BIGINT NULL,
  event VARCHAR(64) NOT NULL,
  ip VARCHAR(64) NOT NULL DEFAULT '',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP
);
CREATE TABLE IF NOT EXISTS friheim_allowance (
  account_id BIGINT NOT NULL PRIMARY KEY,
  manuals_used INT NOT NULL DEFAULT 0,
  gums_used INT NOT NULL DEFAULT 0,
  week_start DATE NULL
);
INSERT INTO friheim_allowance (account_id, manuals_used, gums_used)
VALUES (2000001, 1, 0) ON DUPLICATE KEY UPDATE manuals_used = VALUES(manuals_used);
INSERT INTO `char` (char_id, name, online, account_id, char_num, class, base_level, job_level, last_map) VALUES
  (150010, 'PanelHero', 0, 2000001, 0, 0, 12, 10, 'izlude_c')
ON DUPLICATE KEY UPDATE account_id = VALUES(account_id);
CREATE TABLE IF NOT EXISTS friheim_account_identity (
  issuer VARCHAR(255) NOT NULL,
  subject VARCHAR(255) NOT NULL,
  account_id BIGINT NOT NULL,
  linked_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  last_used_at TIMESTAMP NULL,
  PRIMARY KEY (issuer, subject)
);
CREATE TABLE IF NOT EXISTS friheim_pending_identity (
  token_hash CHAR(64) NOT NULL PRIMARY KEY,
  issuer VARCHAR(255) NOT NULL,
  subject VARCHAR(255) NOT NULL,
  email VARCHAR(255) NOT NULL DEFAULT '',
  email_verified TINYINT NOT NULL DEFAULT 0,
  display_name VARCHAR(64) NOT NULL DEFAULT '',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  expires_at TIMESTAMP NOT NULL,
  UNIQUE KEY uq_pending_identity (issuer, subject)
);
