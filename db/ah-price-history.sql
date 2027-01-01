-- Public Auction House price history (2027-01-01). Apply per realm
-- database, replacing <realm_db> and the user with that realm's
-- least-privilege API login. The endpoint is public but read-only
-- and aggregate-only: it selects item_id/amount/price/currency/
-- segment/created_at for kind='sell' rows and never account_id or
-- counterpart, so the grant below is column-scoped to exactly that.
-- Passwords come from the secret store, never from git.
GRANT SELECT (kind, item_id, amount, price, currency_code, created_at)
  ON <realm_db>.friheim_ah_history TO 'friheim_panel'@'%';
FLUSH PRIVILEGES;

-- Aggregate lookup index: one item, sell side only, time window.
-- Additive and blue/green safe (old generations ignore it).
ALTER TABLE <realm_db>.friheim_ah_history
  ADD INDEX IF NOT EXISTS idx_ah_history_price
    (item_id, kind, created_at);

-- If a realm later gains segment / currency_item_id columns on
-- friheim_ah_history, extend the column grant above with them;
-- the API discovers those columns and selects them when present.
