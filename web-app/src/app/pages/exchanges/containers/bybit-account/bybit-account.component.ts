import { CommonModule } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnDestroy, OnInit, inject } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { ActivatedRoute, RouterLink } from '@angular/router';
import { Subject, catchError, finalize, forkJoin, of, switchMap, takeUntil, timer } from 'rxjs';
import {
  BACKFILL_POLL_INTERVAL_MS,
  BackfillJobStatus,
  BybitBackfillHistoryResponse,
  ExchangeBackfillJobDto,
  backfillStatusClasses,
  backfillStatusLabel,
  formatBackfillDateOnly,
  formatBackfillPeriod,
  formatBackfillSummary,
  isBackfillJobActive,
} from 'src/app/core/models/bybit-backfill';
import { BybitConnectionGroupDto, BybitSubaccountRowDto } from 'src/app/core/models/bybit-connection-group';
import { BybitSubMemberDto } from 'src/app/core/models/bybit-sub-member';
import { ExchangeAccountDetailDto, ExchangeConnectionDto, ExchangeTransactionDto } from 'src/app/core/models/exchange-account';
import { Response } from 'src/app/core/models/response';
import { SyncLogEntry } from 'src/app/core/models/sync-log-entry';
import { ExchangeService } from 'src/app/core/services/exchange.service';

@Component({
  selector: 'app-bybit-account',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink],
  templateUrl: './bybit-account.component.html',
})
export class BybitAccountComponent implements OnInit, OnDestroy {
  private exchangeService = inject(ExchangeService);
  private route = inject(ActivatedRoute);
  private destroy$ = new Subject<void>();
  private stopPolling$ = new Subject<void>();
  private polling = false;
  private destroyed = false;
  private trackedActiveJobId: number | null = null;
  private toastTimeout: ReturnType<typeof setTimeout> | null = null;

  accountId = Number(this.route.snapshot.paramMap.get('accountId'));
  account: ExchangeAccountDetailDto | null = null;
  transactions: ExchangeTransactionDto[] = [];
  logs: SyncLogEntry[] = [];
  subMembers: BybitSubMemberDto[] = [];
  connectionRow: BybitSubaccountRowDto | null = null;
  activeBackfillJob: ExchangeBackfillJobDto | null = null;
  backfillHistory: ExchangeBackfillJobDto[] = [];
  apiKey = '';
  apiSecret = '';
  nickname = '';
  region: 'Global' | 'Eu' = 'Global';
  selectedExternalId = '';
  loading = true;
  saving = false;
  testing = false;
  syncing = false;
  backfilling = false;
  toggling = false;
  savingNickname = false;
  mapping = false;
  removing = false;
  loadError = '';
  toastMessage = '';
  today = new Date().toISOString().slice(0, 10);
  backfillDate = '';

  ngOnInit(): void {
    this.load();
  }

  ngOnDestroy(): void {
    this.destroyed = true;
    this.stopBackfillPolling();
    this.stopPolling$.complete();
    this.destroy$.next();
    this.destroy$.complete();
    if (this.toastTimeout) {
      clearTimeout(this.toastTimeout);
    }
  }

  get connection(): ExchangeConnectionDto | null {
    return this.account?.connections[0] ?? null;
  }

  get name(): string {
    return this.account?.accountName ?? this.connectionRow?.name ?? 'Exchange account';
  }

  get canMap(): boolean {
    return !!this.selectedExternalId && !this.mapping;
  }

  get hasActiveBackfill(): boolean {
    return isBackfillJobActive(this.activeBackfillJob);
  }

  load(showSpinner = true): void {
    const silent = !showSpinner;
    if (showSpinner) {
      this.loading = true;
      this.loadError = '';
    }
    forkJoin({
      detail: this.exchangeService.getExchangeAccountDetail(this.accountId, silent).pipe(catchError((error: HttpErrorResponse) => of(this.failedResponse<ExchangeAccountDetailDto>(error, 'Could not load exchange account')))),
      transactions: this.exchangeService.getExchangeTransactions(this.accountId, 20, silent).pipe(catchError(() => of(this.emptyResponse<ExchangeTransactionDto[]>()))),
      logs: this.exchangeService.getSyncLogs(this.accountId, undefined, silent).pipe(catchError(() => of(this.emptyResponse<SyncLogEntry[]>()))),
      groups: this.exchangeService.getBybitConnectionGroups(silent).pipe(catchError(() => of(this.emptyResponse<BybitConnectionGroupDto[]>()))),
      subMembers: this.exchangeService.getBybitSubMembers(silent).pipe(catchError(() => of(this.emptyResponse<BybitSubMemberDto[]>()))),
      backfillHistory: this.exchangeService.getBybitBackfillHistory(this.accountId, 50, silent).pipe(catchError(() => of(null))),
    })
      .pipe(takeUntil(this.destroy$))
      .subscribe(({ detail, transactions, logs, groups, subMembers, backfillHistory }) => {
        if (showSpinner) {
          this.loading = false;
        }
        if (!detail.isSuccess || !detail.data) {
          if (showSpinner) {
            this.loadError = detail.message;
          }
          return;
        }
        this.account = detail.data;
        if (showSpinner) {
          this.nickname = detail.data.accountName;
        }
        this.transactions = transactions.data ?? [];
        this.logs = logs.data ?? [];
        this.subMembers = subMembers.data ?? [];
        const connectionGroups = (groups.data ?? []) as BybitConnectionGroupDto[];
        this.connectionRow = connectionGroups.flatMap(group => group.subaccounts).find(account => account.accountId === this.accountId) ?? null;
        if (showSpinner) {
          this.selectedExternalId = this.connectionRow?.externalId ?? '';
        }
        if (backfillHistory?.isSuccess && backfillHistory.data) {
          this.applyBackfillHistory(backfillHistory.data, false);
        }
      });
  }

  saveCredentials(): void {
    if (this.saving) return;
    this.saving = true;
    this.loadError = '';
    this.exchangeService.saveBybitCredentials(this.accountId, this.apiKey, this.apiSecret, undefined, undefined, this.region)
      .pipe(finalize(() => this.clearCredentialForm()), takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.saving = false;
          if (response.isSuccess) {
            this.toast(response.message);
            this.load();
          } else {
            this.loadError = response.message;
          }
        },
        error: error => {
          this.saving = false;
          this.loadError = this.errorMessage(error, 'Could not save credentials');
        },
      });
  }

  testConnection(): void {
    this.testing = true;
    this.exchangeService.testBybitConnection(this.accountId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.testing = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.testing = false;
          this.toast(this.errorMessage(error, 'Connection test failed'));
        },
      });
  }

  syncNow(): void {
    if (this.syncing || this.hasActiveBackfill) return;
    this.syncing = true;
    this.exchangeService.syncBybitAccount(this.accountId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.syncing = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.syncing = false;
          this.toast(this.errorMessage(error, 'Could not synchronize account'));
        },
      });
  }

  backfill(): void {
    if (this.backfilling || this.hasActiveBackfill || !this.backfillDate) return;
    this.backfilling = true;
    this.exchangeService.backfillBybitAccount(this.accountId, this.backfillDate)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.backfilling = false;
          this.toast(response.message || 'Bybit historical import queued successfully.');
          if (response.isSuccess && response.data) {
            const job = response.data;
            this.activeBackfillJob = job;
            this.trackedActiveJobId = job.id;
            this.backfillHistory = [job, ...this.backfillHistory.filter(existing => existing.id !== job.id)];
            this.startBackfillPolling();
          } else if (response.isSuccess) {
            this.refreshBackfillHistory(false);
          }
        },
        error: error => {
          this.backfilling = false;
          this.toast(this.errorMessage(error, 'Could not queue historical import'));
          if (error.status === 409) {
            this.refreshBackfillHistory(false);
          }
        },
      });
  }

  toggle(): void {
    this.toggling = true;
    this.exchangeService.toggleBybitAccount(this.accountId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.toggling = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.toggling = false;
          this.toast(this.errorMessage(error, 'Could not update synchronization'));
        },
      });
  }

  saveNickname(): void {
    const name = this.nickname.trim();
    if (this.savingNickname || !name || name === this.account?.accountName) return;
    this.savingNickname = true;
    this.exchangeService.renameBybitAccount(this.accountId, name)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.savingNickname = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.savingNickname = false;
          this.toast(this.errorMessage(error, 'Could not save account nickname'));
        },
      });
  }

  mapAccount(): void {
    if (!this.canMap) return;
    this.mapping = true;
    this.exchangeService.mapBybitAccount(this.accountId, this.selectedExternalId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.mapping = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.mapping = false;
          this.toast(this.errorMessage(error, 'Could not map account'));
        },
      });
  }

  removeAccount(): void {
    if (!window.confirm('Remove this Bybit exchange account? Its portfolio history remains available.')) return;
    this.removing = true;
    this.exchangeService.deleteCredentials(this.accountId)
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.removing = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.removing = false;
          this.toast(this.errorMessage(error, 'Could not remove the exchange account'));
        },
      });
  }

  statusLabel(): string {
    if (this.connectionRow?.status === 'ok' || this.connection?.status === 'Connected') return 'Connected';
    if (this.connectionRow?.status === 'err' || (this.connection?.errorCount ?? 0) > 0) return 'Error';
    if (this.connectionRow?.status === 'paused') return 'Synchronization paused';
    return 'Setup needed';
  }

  statusClasses(): string {
    const label = this.statusLabel();
    if (label === 'Connected') return 'bg-green-50 text-green-700 dark:bg-green-900/30 dark:text-green-300';
    if (label === 'Error') return 'bg-red-50 text-red-700 dark:bg-red-900/30 dark:text-red-300';
    if (label === 'Synchronization paused') return 'bg-gray-100 text-gray-600 dark:bg-gray-700 dark:text-gray-300';
    return 'bg-yellow-50 text-yellow-700 dark:bg-yellow-900/30 dark:text-yellow-300';
  }

  backfillStatusLabel(status: BackfillJobStatus): string {
    return backfillStatusLabel(status);
  }

  backfillStatusClasses(status: BackfillJobStatus): string {
    return backfillStatusClasses(status);
  }

  formatBackfillPeriod(job: ExchangeBackfillJobDto): string {
    return formatBackfillPeriod(job);
  }

  formatBackfillCursor(job: ExchangeBackfillJobDto): string {
    return formatBackfillDateOnly(job.cursorUtc);
  }

  formatBackfillSummary(job: ExchangeBackfillJobDto): string {
    return formatBackfillSummary(job);
  }

  formatDate(value: string | null): string {
    return value ? new Date(value).toLocaleString() : 'Never';
  }

  toast(message: string): void {
    this.toastMessage = message;
    if (this.toastTimeout) {
      clearTimeout(this.toastTimeout);
    }
    this.toastTimeout = setTimeout(() => {
      this.toastMessage = '';
      this.toastTimeout = null;
    }, 3500);
  }

  private refreshBackfillHistory(notifyTransition: boolean): void {
    this.exchangeService.getBybitBackfillHistory(this.accountId, 50, true)
      .pipe(catchError(() => of(null)), takeUntil(this.destroy$))
      .subscribe(response => {
        if (response?.isSuccess && response.data) {
          this.applyBackfillHistory(response.data, notifyTransition);
        }
      });
  }

  private applyBackfillHistory(data: BybitBackfillHistoryResponse | null | undefined, notifyTransition: boolean): void {
    this.backfillHistory = data?.history ?? [];
    const nextActive = data?.activeJob
      ?? data?.activeJobs?.find(job => job.accountId === this.accountId)
      ?? null;

    if (nextActive && isBackfillJobActive(nextActive)) {
      this.activeBackfillJob = nextActive;
      this.trackedActiveJobId = nextActive.id;
      this.startBackfillPolling();
      return;
    }

    const finishedJobId = this.trackedActiveJobId;
    this.activeBackfillJob = null;
    this.trackedActiveJobId = null;
    this.stopBackfillPolling();

    if (notifyTransition && finishedJobId !== null) {
      const finishedJob = this.backfillHistory.find(job => job.id === finishedJobId);
      if (finishedJob?.status === 'Failed') {
        this.toast(`Historical import failed: ${finishedJob.errorMessage || 'Check import history for details.'}`);
      } else if (finishedJob?.status === 'Completed') {
        this.toast(`Historical import completed (${finishedJob.totalImported} imported).`);
      }
      this.load(false);
    }
  }

  private startBackfillPolling(): void {
    if (this.polling || this.destroyed) return;
    this.polling = true;
    timer(BACKFILL_POLL_INTERVAL_MS, BACKFILL_POLL_INTERVAL_MS)
      .pipe(
        switchMap(() => this.exchangeService.getBybitBackfillHistory(this.accountId, 50, true).pipe(catchError(() => of(null)))),
        takeUntil(this.stopPolling$),
        takeUntil(this.destroy$),
      )
      .subscribe(response => {
        if (response?.isSuccess && response.data) {
          this.applyBackfillHistory(response.data, true);
        }
      });
  }

  private stopBackfillPolling(): void {
    if (!this.polling) return;
    this.polling = false;
    this.stopPolling$.next();
  }

  private clearCredentialForm(): void {
    this.apiKey = '';
    this.apiSecret = '';
  }

  private emptyResponse<T>(): Response<T> {
    return { data: [], isSuccess: true, message: 'ok' };
  }

  private failedResponse<T>(error: HttpErrorResponse, fallback: string): Response<T> {
    return { data: null, isSuccess: false, message: this.errorMessage(error, fallback) };
  }

  private errorMessage(error: HttpErrorResponse, fallback: string): string {
    return typeof error.error?.message === 'string' ? error.error.message : fallback;
  }
}
