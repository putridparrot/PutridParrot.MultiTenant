-- What the apps connect as. Row-level security only protects anything if this role is neither a superuser nor BYPASSRLS.
CREATE ROLE app LOGIN PASSWORD 'app' NOSUPERUSER NOBYPASSRLS;
