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
