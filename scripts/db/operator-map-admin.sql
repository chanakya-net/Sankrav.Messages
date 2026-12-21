-- One reviewed account/link pair only. Zero updates require reconciliation unless already mapped.
-- Use the read-only inventory first. Keep dashboard admission closed through verification.
\set ON_ERROR_STOP on
BEGIN;
SELECT pg_advisory_xact_lock(hashtextextended(:'scope', 10));
WITH reviewed AS (
    SELECT a."Id", a."Scope", a."Login", h."Actor", h."At", l."State"
    FROM "OperatorAccount" a
    JOIN "OperatorIdentityLink" l ON l."AccountId" = a."Id" AND l."Scope" = a."Scope" AND l."Generation" = a."Generation"
    JOIN "IdentityEnrollment" e ON e."AccountId" = a."Id" AND e."Scope" = a."Scope"
        AND e."Issuer" = l."Issuer" AND e."Product" = l."Product" AND e."Subject" = l."Subject"
    JOIN "AuditEntry" h ON h."Scope" = a."Scope" AND h."TraceReference" = e."Id" AND h."OperatorId" = a."Id"
        AND h."Action" = 'Identity approval' AND h."Actor" <> a."Login" AND h."At" = e."Decided"
    WHERE a."Scope" = :'scope' AND a."Id" = :'account'::uuid AND l."Id" = :'link'::uuid
      AND l."Issuer" = :'issuer' AND l."Product" = :'product'
      AND a."Enabled" AND a."Role" IS NULL AND e."State" = 'approved'
      AND a."Login" ~ '^[a-z][a-z0-9-]{0,39}$' AND a."Login" NOT IN ('provider','system','local-admin')
      AND ((l."State" = 'active' AND l."LinkedAt" IS NOT NULL AND l."ProtectedAt" IS NOT NULL)
           OR (l."State" IN ('approved','provisioning') AND l."ProtectedAt" IS NULL))
      AND NOT EXISTS (SELECT FROM "OperatorIdentityLink" o WHERE o."AccountId" = a."Id" AND o."Id" <> l."Id")
      AND NOT EXISTS (SELECT FROM "OperatorInvitation" i WHERE i."Scope" = a."Scope" AND i."AccountId" = a."Id")
      AND NOT EXISTS (SELECT FROM "IdentityProductSubject" s WHERE s."Scope" = a."Scope" AND s."Issuer" = l."Issuer"
                      AND s."Product" = l."Product" AND s."Subject" = l."Subject" AND s."State" <> 'active')
    ORDER BY h."At" DESC LIMIT 1
), mapped AS (
    UPDATE "OperatorAccount" a SET "Role" = 'Admin', "AccessVersion" = "AccessVersion" + 1,
        "Creator" = r."Actor", "Created" = r."At", "Changed" = now()
    FROM reviewed r WHERE a."Id" = r."Id" AND a."Scope" = r."Scope" AND a."Role" IS NULL
    RETURNING a."Id", a."Scope", r."State"
)
INSERT INTO "AccessEvent" ("Id","Scope","TargetId","Actor","State","Reason","Role","At")
SELECT gen_random_uuid(),"Scope","Id", 'system', 'Mapped', "State", 'Admin', now() FROM mapped
RETURNING "TargetId", "Role", "Reason";
COMMIT;
