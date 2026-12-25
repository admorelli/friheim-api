#!/bin/bash
# Runs inside the throwaway MariaDB test container on first init.
# Creates the least-privilege API user: SELECT on the char table only.
set -euo pipefail
mariadb -uroot -p"$MARIADB_ROOT_PASSWORD" <<SQL
CREATE USER IF NOT EXISTS 'friheim_api_ro'@'%' IDENTIFIED BY '${FRIHEIM_API_DB_PASSWORD}';
GRANT SELECT ON ragnarok.\`char\` TO 'friheim_api_ro'@'%';
-- Test stack only: the same throwaway user doubles as panel user.
-- Production uses db/panel-grants.sql with a separate friheim_panel user.
GRANT SELECT, UPDATE (user_pass) ON ragnarok.login TO 'friheim_api_ro'@'%';
GRANT SELECT, INSERT, UPDATE ON ragnarok.friheim_account_auth TO 'friheim_api_ro'@'%';
GRANT SELECT, INSERT, DELETE ON ragnarok.friheim_panel_session TO 'friheim_api_ro'@'%';
GRANT INSERT ON ragnarok.friheim_panel_audit TO 'friheim_api_ro'@'%';
GRANT SELECT, INSERT, DELETE ON ragnarok.friheim_game_ticket TO 'friheim_api_ro'@'%';
GRANT SELECT ON ragnarok.friheim_allowance TO 'friheim_api_ro'@'%';
GRANT SELECT, INSERT ON ragnarok.friheim_account_identity TO 'friheim_api_ro'@'%';
GRANT SELECT, INSERT, DELETE ON ragnarok.friheim_pending_identity TO 'friheim_api_ro'@'%';
GRANT INSERT ON ragnarok.login TO 'friheim_api_ro'@'%';
FLUSH PRIVILEGES;
SQL
