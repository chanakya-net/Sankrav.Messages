const labels: Record<string, string> = {
  BudgetExceeded: 'Blocked: not enough balance, or the balance is on hold',
  PricingUnavailable: 'Blocked: no price for this message type or country',
  StatementFrozen: 'Blocked: a Meta statement discrepancy needs review',
};

export function blockReason(reason?: string | null): string {
  return reason ? labels[reason] ?? reason : '';
}
