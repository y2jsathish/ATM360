/* OPTIONAL, NOT APPLIED AUTOMATICALLY. Needs approval before it is run on any database.
   Lets the REST API role read the quarantine list for GET /api/v1/ingest/quarantine (read-only; no payload is stored in this table).
   Rollback: REVOKE SELECT ON evt.QuarantinedEvents FROM atm360_api; */
GRANT SELECT ON evt.QuarantinedEvents TO atm360_api;
