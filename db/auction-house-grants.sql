-- Auction House panel grants (Allan, 2026-12-27). Apply per realm
-- database, replacing <realm_db> and the user with that realm's
-- least-privilege API login (the same login family as
-- db/panel-grants.sql; passwords come from the secret store,
-- never from git). The website never receives these credentials:
-- browser -> site proxy -> this API -> realm database.
--
-- Reads for browse/orders/mine/claims/history, escrow writes for
-- buy/cancel. No DELETE: claims are collected in game, history is
-- append-only. The only character write is the zeny debit of a
-- website purchase, guarded in code by a row lock + online = 0
-- (see src/AuctionHouse.cs).
GRANT SELECT, INSERT, UPDATE ON <realm_db>.friheim_ah_listing TO 'friheim_panel'@'%';
GRANT SELECT, INSERT, UPDATE ON <realm_db>.friheim_ah_order TO 'friheim_panel'@'%';
GRANT SELECT, INSERT ON <realm_db>.friheim_ah_claim TO 'friheim_panel'@'%';
GRANT SELECT, INSERT ON <realm_db>.friheim_ah_history TO 'friheim_panel'@'%';
-- Multi-currency catalogue/balances (2026-12-27): reads only.
-- Crediting/debiting balances stays in game; the panel never
-- writes friheim_ah_balance or the catalogue.
GRANT SELECT ON <realm_db>.friheim_ah_currency TO 'friheim_panel'@'%';
GRANT SELECT ON <realm_db>.friheim_ah_balance TO 'friheim_panel'@'%';
GRANT SELECT (char_id, account_id, char_num, name, class, base_level,
              job_level, last_map, online, zeny)
  ON <realm_db>.`char` TO 'friheim_panel'@'%';
GRANT UPDATE (zeny) ON <realm_db>.`char` TO 'friheim_panel'@'%';
FLUSH PRIVILEGES;
