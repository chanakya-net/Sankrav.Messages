// The server independently classifies every endpoint. These matches only guide
// preparation of a one-use proof before a sensitive browser request.
const proofPaths: Readonly<Record<string, readonly RegExp[]>> = {
  GET: [
    /^\/v1\/team$/,
    /^\/v1\/template-revisions\/[^/]+\/history$/,
    /^\/v1\/applications\/[^/]+\/(?:budget|ledger|activity)$/,
    /^\/v1\/statements$/,
    /^\/v1\/deliveries\/[^/]+$/,
    /^\/v1\/messages\/[^/]+$/,
    /^\/v1\/test-messages\/[^/]+$/,
    /^\/v1\/audit$/,
  ],
  POST: [
    /^\/v1\/team\/invitations(?:\/[^/]+\/(?:replace|revoke))?$/,
    /^\/v1\/team\/managers\/[^/]+\/(?:restore|disable)$/,
    /^\/v1\/template-imports$/,
    /^\/v1\/template-revisions\/[^/]+\/(?:submit|disable|retire)$/,
    /^\/v1\/applications\/[^/]+\/(?:register|create|edit|rotate|revoke|adjustments|review\/[^/]+)$/,
    /^\/v1\/meta-rates$/,
    /^\/v1\/statements(?:\/preview|\/[^/]+\/release)?$/,
    /^\/v1\/deliveries\/(?:resume|[^/]+\/(?:resend|repair|review))$/,
    /^\/v1\/test-messages$/,
    /^\/v1\/identity\/rotate$/,
  ],
  PUT: [
    /^\/v1\/applications\/[^/]+\/(?:access|budget|template-grants\/[^/]+\/[^/]+)$/,
  ],
};

export function needsOperationProof(method: string, target: string): boolean {
  const path = target.split('?', 1)[0].replace(/\/+$/, '');
  return proofPaths[method.toUpperCase()]?.some(pattern => pattern.test(path.toLowerCase())) ?? false;
}
