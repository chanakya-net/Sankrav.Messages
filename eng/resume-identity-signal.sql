\set ON_ERROR_STOP on
BEGIN;
UPDATE "IdentitySignalWork" SET "Attempts"=0, "State"='pending', "Due"=greatest("Due",now())
WHERE "Id"=:'signal_id'::uuid AND "State"='parked'
RETURNING "Id" \gset resumed_
COMMIT;
