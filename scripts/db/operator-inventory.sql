-- Run after the additive migration with psql -v scope=... -v issuer=... -v product=...
-- No provider subjects, cryptographic material or recipient data in the output.
BEGIN READ ONLY;
SELECT a."Id" AS account, a."Login", a."Role", a."Enabled", a."Generation",
       l."Id" AS link, l."State", l."Generation" = a."Generation" AS current_generation,
       l."Issuer" = :'issuer' AND l."Product" = :'product' AS deployment,
       l."LinkedAt" IS NOT NULL AS linked, l."ProtectedAt" IS NOT NULL AS protected,
       coalesce(s."State", 'unobserved') AS central_state,
       (SELECT count(*) FROM "IdentityEnrollment" e
        WHERE e."AccountId" = a."Id" AND e."Scope" = a."Scope" AND e."Issuer" = l."Issuer"
          AND e."Product" = l."Product" AND e."Subject" = l."Subject" AND e."State" = 'approved') AS approval_count
FROM "OperatorAccount" a
LEFT JOIN "OperatorIdentityLink" l ON l."AccountId" = a."Id" AND l."Scope" = a."Scope"
LEFT JOIN "IdentityProductSubject" s ON (s."Scope",s."Issuer",s."Product",s."Subject")
                                    = (l."Scope",l."Issuer",l."Product",l."Subject")
WHERE a."Scope" = :'scope' ORDER BY a."Login", l."Generation";
SELECT "State", count(*) FROM "IdentityEnrollment" WHERE "Scope" = :'scope' GROUP BY "State";
SELECT count(*) AS unrevoked_legacy FROM "OperatorSession" s JOIN "OperatorAccount" a ON a."Id" = s."AccountId"
WHERE a."Scope" = :'scope' AND s."AccessVersion" = 0 AND NOT s."Revoked";
COMMIT;
