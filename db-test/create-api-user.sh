#!/bin/bash
# Runs inside the throwaway MariaDB test container on first init.
# Creates the least-privilege API user: SELECT on the char table only.
set -euo pipefail
mariadb -uroot -p"$MARIADB_ROOT_PASSWORD" <<SQL
CREATE USER IF NOT EXISTS 'friheim_api_ro'@'%' IDENTIFIED BY '${FRIHEIM_API_DB_PASSWORD}';
GRANT SELECT ON ragnarok.\`char\` TO 'friheim_api_ro'@'%';
FLUSH PRIVILEGES;
SQL
