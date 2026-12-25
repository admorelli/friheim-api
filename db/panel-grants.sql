-- Least-privilege panel DB user (run as admin; set the password via
-- your secret store, never commit it). Separate from the SELECT-only
-- status user and from any future registration write user.
-- CREATE USER 'friheim_panel'@'%' IDENTIFIED BY '<from secret store>';
GRANT SELECT (account_id, userid, user_pass, email, group_id, state, logincount, lastlogin)
  ON ragnarok.login TO 'friheim_panel'@'%';
GRANT UPDATE (user_pass) ON ragnarok.login TO 'friheim_panel'@'%';
GRANT SELECT (char_id, account_id, char_num, name, class, base_level, job_level, last_map, online)
  ON ragnarok.`char` TO 'friheim_panel'@'%';
GRANT SELECT, INSERT, UPDATE ON ragnarok.friheim_account_auth TO 'friheim_panel'@'%';
GRANT SELECT, INSERT, DELETE ON ragnarok.friheim_panel_session TO 'friheim_panel'@'%';
GRANT INSERT ON ragnarok.friheim_panel_audit TO 'friheim_panel'@'%';
GRANT SELECT ON ragnarok.friheim_allowance TO 'friheim_panel'@'%';
GRANT SELECT, INSERT, DELETE ON ragnarok.friheim_game_ticket TO 'friheim_panel'@'%';
-- Gateway route claim (validate-game-ticket): column-scoped.
GRANT UPDATE (gateway_claimed_at) ON ragnarok.friheim_game_ticket TO 'friheim_panel'@'%';
-- Registration without SSO (Allan, 2026-12-25): the global API is the
-- only writer; narrow column grants, no UPDATE/DELETE on login except
-- the compensating delete of a just-created row without a hash.
GRANT INSERT (userid, user_pass, sex, email, group_id, character_slots)
  ON ragnarok.login TO 'friheim_panel'@'%';
GRANT DELETE ON ragnarok.login TO 'friheim_panel'@'%';
GRANT SELECT, INSERT, UPDATE ON ragnarok.friheim_email_verification TO 'friheim_panel'@'%';
GRANT SELECT, INSERT ON ragnarok.friheim_realm_account TO 'friheim_panel'@'%';
FLUSH PRIVILEGES;
