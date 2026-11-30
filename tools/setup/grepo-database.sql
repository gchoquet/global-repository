-- Global Repository: the catalog database and its two logins. Run ONCE as a PostgreSQL superuser (e.g. postgres):
--   psql -h 127.0.0.1 -U postgres -v grepo_pw="'choose-one'" -v reader_pw="'choose-another'" -f grepo-database.sql
-- grepo         owns the catalog and writes it (the watcher, the web page, the command line); never a superuser.
-- grepo_reader  agents (the MCP server): may connect to the catalog only, and read it; cannot write.
-- Put both passwords in %APPDATA%\postgresql\pgpass.conf (see README); grepo never stores a password itself.

CREATE ROLE grepo LOGIN PASSWORD :grepo_pw NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE ROLE grepo_reader LOGIN PASSWORD :reader_pw NOSUPERUSER NOCREATEDB NOCREATEROLE;
CREATE DATABASE grepo OWNER grepo;
REVOKE CONNECT ON DATABASE grepo FROM PUBLIC;
GRANT CONNECT ON DATABASE grepo TO grepo_reader;

\connect grepo
CREATE EXTENSION IF NOT EXISTS pg_trgm;                       -- typo-tolerant name search
ALTER DEFAULT PRIVILEGES FOR ROLE grepo GRANT SELECT ON TABLES TO grepo_reader;   -- every table grepo creates
