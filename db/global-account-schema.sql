-- Friheim global account (Allan, 2026-12-25): one sign-in for
-- launcher, site and panel; the realm (Pure/Swift/Storm) is chosen
-- after sign-in, before a game ticket is issued. Apply to the
-- global account database (the home/Pure realm database) only.
-- Identity, Argon2id hash, panel sessions and SSO identities
-- (friheim_account_identity) already live there keyed by the global
-- account_id; this table links that account to the shadow login row
-- provisioned in each other realm's own database. Shadow rows carry
-- an empty user_pass and no password hash: realm login-servers are
-- ticket-only, and tickets are minted in the selected realm's
-- database bound to that realm's account_id, so characters and
-- economy stay isolated per realm and a ticket can never cross
-- realms. The API also creates this table idempotently on first
-- use; this file is the reviewed record.
CREATE TABLE IF NOT EXISTS friheim_realm_account (
  global_account_id BIGINT NOT NULL,
  realm VARCHAR(32) NOT NULL,
  realm_account_id BIGINT NOT NULL,
  created_at TIMESTAMP NOT NULL DEFAULT CURRENT_TIMESTAMP,
  PRIMARY KEY (global_account_id, realm),
  UNIQUE KEY uq_realm_account (realm, realm_account_id)
) ENGINE=InnoDB;
