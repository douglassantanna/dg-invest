export type BackfillJobStatus = 'Queued' | 'Running' | 'Completed' | 'Failed';

export interface ExchangeBackfillJobDto {
  id: number;
  accountId: number;
  accountName: string;
  exchange: string;
  status: BackfillJobStatus;
  fromDateUtc: string;
  toDateUtc: string;
  cursorUtc: string;
  progressPercent: number;
  createdAtUtc: string;
  startedAtUtc: string | null;
  updatedAtUtc: string;
  completedAtUtc: string | null;
  importedOrders: number;
  importedDeposits: number;
  importedWithdrawals: number;
  importedTransfers: number;
  totalImported: number;
  skippedItems: number;
  errorMessage?: string | null;
}

export interface BybitBackfillHistoryResponse {
  activeJob?: ExchangeBackfillJobDto | null;
  activeJobs: ExchangeBackfillJobDto[];
  history: ExchangeBackfillJobDto[];
}

export const BACKFILL_POLL_INTERVAL_MS = 6000;

export function isBackfillJobActive(job: ExchangeBackfillJobDto | null | undefined): boolean {
  return job?.status === 'Queued' || job?.status === 'Running';
}

export function backfillStatusLabel(status: BackfillJobStatus): string {
  switch (status) {
    case 'Queued':
      return 'Queued';
    case 'Running':
      return 'Importing...';
    case 'Completed':
      return 'Completed';
    case 'Failed':
      return 'Failed';
  }
}

export function backfillStatusClasses(status: BackfillJobStatus): string {
  switch (status) {
    case 'Queued':
      return 'bg-yellow-50 text-yellow-800 dark:bg-yellow-900/30 dark:text-yellow-300';
    case 'Running':
      return 'bg-blue-50 text-blue-700 dark:bg-blue-900/30 dark:text-blue-300';
    case 'Completed':
      return 'bg-green-50 text-green-700 dark:bg-green-900/30 dark:text-green-300';
    case 'Failed':
      return 'bg-red-50 text-red-700 dark:bg-red-900/30 dark:text-red-300';
  }
}

export function formatBackfillDateOnly(value: string | null | undefined): string {
  if (!value) return '—';
  const parsed = new Date(value);
  if (Number.isNaN(parsed.getTime())) return value;
  return parsed.toISOString().slice(0, 10);
}

export function formatBackfillPeriod(job: Pick<ExchangeBackfillJobDto, 'fromDateUtc' | 'toDateUtc'>): string {
  return `${formatBackfillDateOnly(job.fromDateUtc)} → ${formatBackfillDateOnly(job.toDateUtc)}`;
}

export function formatBackfillSummary(job: ExchangeBackfillJobDto): string {
  const parts: string[] = [];
  if (job.importedOrders > 0) parts.push(`${job.importedOrders} ${job.importedOrders === 1 ? 'order' : 'orders'}`);
  if (job.importedDeposits > 0) parts.push(`${job.importedDeposits} ${job.importedDeposits === 1 ? 'deposit' : 'deposits'}`);
  if (job.importedWithdrawals > 0) parts.push(`${job.importedWithdrawals} ${job.importedWithdrawals === 1 ? 'withdrawal' : 'withdrawals'}`);
  if (job.importedTransfers > 0) parts.push(`${job.importedTransfers} ${job.importedTransfers === 1 ? 'transfer' : 'transfers'}`);

  const importedLabel = parts.length > 0
    ? `${job.totalImported} imported (${parts.join(', ')})`
    : `${job.totalImported} imported`;

  return job.skippedItems > 0
    ? `${importedLabel} · ${job.skippedItems} skipped`
    : importedLabel;
}
