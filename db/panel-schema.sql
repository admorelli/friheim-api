-- Friheim panel + Argon2id auth schema (apply once, before deploying
-- the patched login-server; see docs/control-panel.md in the umbrella).
-- One account for game and site: hashes live here because rAthena
-- login.user_pass is varchar(32) and cannot hold an Argon2id PHC hash.
CREATE TABLE IF NOT EXISTS friheim_account_auth (
  account_id BIGINT NOT NULL PRIMARY KEY,
  password_hash VARCHAR(255) NOT NULL,
  updated_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS friheim_panel_session (
  token_hash CHAR(64) NOT NULL PRIMARY KEY,
  account_id BIGINT NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  expires_at TIMESTAMP NOT NULL,
  ip VARCHAR(64) NOT NULL DEFAULT '',
  user_agent VARCHAR(255) NOT NULL DEFAULT '',
  INDEX idx_session_account (account_id)
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS friheim_panel_audit (
  id BIGINT NOT NULL AUTO_INCREMENT PRIMARY KEY,
  account_id BIGINT NULL,
  event VARCHAR(64) NOT NULL,
  ip VARCHAR(64) NOT NULL DEFAULT '',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  INDEX idx_audit_account (account_id, created_at)
) ENGINE=InnoDB;
CREATE TABLE IF NOT EXISTS friheim_allowance (
  account_id BIGINT NOT NULL PRIMARY KEY,
  manuals_used INT NOT NULL DEFAULT 0,
  gums_used INT NOT NULL DEFAULT 0,
  week_start DATE NULL
) ENGINE=InnoDB;

-- SSO identities (design only, Allan 2026-12-25; not wired to any
-- public login yet). One game account may link several external
-- identities; identity is (issuer, subject), never email. Linking
-- requires an authenticated panel session + re-authentication;
-- there is no auto-merge by matching email.
CREATE TABLE IF NOT EXISTS friheim_account_identity (
  issuer VARCHAR(255) NOT NULL,
  subject VARCHAR(255) NOT NULL,
  account_id BIGINT NOT NULL,
  linked_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  last_used_at TIMESTAMP NULL,
  PRIMARY KEY (issuer, subject),
  INDEX idx_identity_account (account_id)
) ENGINE=InnoDB;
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
) ENGINE=InnoDB;


-- Single-use game login tickets issued by the launcher-authenticated
-- API session and consumed atomically by the login-server. Only the
-- SHA-256 hash is stored; the raw ticket lives for two minutes.
CREATE TABLE IF NOT EXISTS friheim_game_ticket (
  ticket_hash CHAR(64) NOT NULL PRIMARY KEY,
  account_id BIGINT NOT NULL,
  session_token_hash CHAR(64) NOT NULL,
  ip VARCHAR(64) NOT NULL DEFAULT '',
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  expires_at TIMESTAMP NOT NULL,
  used_at TIMESTAMP NULL,
  -- Set when the TLS gateway claims this ticket for one route;
  -- the login-server still consumes it via used_at.
  gateway_claimed_at TIMESTAMP NULL,
  INDEX idx_game_ticket_account (account_id, expires_at),
  INDEX idx_game_ticket_session (session_token_hash)
) ENGINE=InnoDB;

-- Global account realm links: see db/global-account-schema.sql.
CREATE TABLE IF NOT EXISTS friheim_realm_account (
  global_account_id BIGINT NOT NULL,
  realm VARCHAR(32) NOT NULL,
  realm_account_id BIGINT NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (global_account_id, realm),
  UNIQUE KEY uq_realm_account (realm, realm_account_id)
) ENGINE=InnoDB;

-- Email verification, prepared 2026-12-25: registration records a
-- pending row; no mail is sent until a sender is configured (the API
-- answers emailVerificationSent=false and never fakes a send). A
-- future sender stores only the SHA-256 hash of its single-use token.
CREATE TABLE IF NOT EXISTS friheim_email_verification (
  account_id BIGINT NOT NULL PRIMARY KEY,
  email VARCHAR(255) NOT NULL DEFAULT '',
  token_hash CHAR(64) NULL,
  expires_at TIMESTAMP NULL,
  verified_at TIMESTAMP NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP
) ENGINE=InnoDB;
