import { CommonModule } from '@angular/common';
import { HttpErrorResponse } from '@angular/common/http';
import { Component, OnDestroy, OnInit, inject } from '@angular/core';
import { FormsModule } from '@angular/forms';
import { RouterLink } from '@angular/router';
import { Subject, catchError, finalize, forkJoin, of, switchMap, takeUntil, timer } from 'rxjs';
import {
  BACKFILL_POLL_INTERVAL_MS,
  BackfillJobStatus,
  BybitBackfillHistoryResponse,
  ExchangeBackfillJobDto,
  backfillStatusClasses,
  backfillStatusLabel,
  formatBackfillPeriod,
  formatBackfillSummary,
} from 'src/app/core/models/bybit-backfill';
import { BybitConnectionGroupDto, BybitSubaccountRowDto } from 'src/app/core/models/bybit-connection-group';
import { BybitSubMemberDto } from 'src/app/core/models/bybit-sub-member';
import { Response } from 'src/app/core/models/response';
import { SyncStatusDto } from 'src/app/core/models/sync-status';
import { ExchangeService } from 'src/app/core/services/exchange.service';
import { DigitsOnlyDirective } from 'src/app/core/directives/digits-only.directive';

export interface BybitAccountRow extends BybitSubaccountRowDto {
  lastSyncAt: string | null;
  errorCount: number;
  lastErrorMessage: string | null;
}

@Component({
  selector: 'app-bybit-integration',
  standalone: true,
  imports: [CommonModule, FormsModule, RouterLink, DigitsOnlyDirective],
  templateUrl: './bybit-integration.component.html',
})
export class BybitIntegrationComponent implements OnInit, OnDestroy {
  private exchangeService = inject(ExchangeService);
  private destroy$ = new Subject<void>();
  private stopPolling$ = new Subject<void>();
  private polling = false;
  private hadActiveJobs = false;
  private toastTimeout: ReturnType<typeof setTimeout> | null = null;

  accounts: BybitAccountRow[] = [];
  groups: BybitConnectionGroupDto[] = [];
  integrationState: BybitConnectionGroupDto | null = null;
  subMembers: BybitSubMemberDto[] = [];
  activeBackfillJobs: ExchangeBackfillJobDto[] = [];
  backfillHistory: ExchangeBackfillJobDto[] = [];
  private activeBackfillByAccountId = new Map<number, ExchangeBackfillJobDto>();
  apiKey = '';
  apiSecret = '';
  masterUid = '';
  region: 'Global' | 'Eu' = 'Global';
  loading = true;
  saving = false;
  discovering = false;
  disconnecting = false;
  loadError = '';
  toastMessage = '';

  ngOnInit(): void {
    this.load();
  }

  ngOnDestroy(): void {
    this.stopBackfillPolling();
    this.stopPolling$.complete();
    this.destroy$.next();
    this.destroy$.complete();
    if (this.toastTimeout) {
      clearTimeout(this.toastTimeout);
    }
  }

  get accountCount(): number {
    return this.accounts.length;
  }

  get enabledCount(): number {
    return this.isAutoPaused ? 0 : this.accounts.filter(account => account.isEnabled).length;
  }

  get isAutoPaused(): boolean {
    return this.integrationState?.integrationStatus === 'AutoPaused';
  }

  get hasAccounts(): boolean {
    return this.accounts.length > 0;
  }

  activeBackfillFor(accountId: number): ExchangeBackfillJobDto | null {
    return this.activeBackfillByAccountId.get(accountId) ?? null;
  }

  load(showSpinner = true): void {
    if (showSpinner) {
      this.loading = true;
      this.loadError = '';
    }
    forkJoin({
      groups: this.exchangeService.getBybitConnectionGroups().pipe(catchError((error: HttpErrorResponse) => of(this.errorResponse(error)))),
      statuses: this.exchangeService.getSyncStatuses().pipe(catchError(() => of({ data: [], isSuccess: true, message: 'ok' } as Response<SyncStatusDto[]>))),
      subMembers: this.exchangeService.getBybitSubMembers().pipe(catchError(() => of({ data: [], isSuccess: true, message: 'ok' } as Response<BybitSubMemberDto[]>))),
      backfillHistory: this.exchangeService.getBybitBackfillHistory().pipe(catchError(() => of(this.emptyBackfillHistoryResponse()))),
    })
      .pipe(takeUntil(this.destroy$))
      .subscribe(({ groups, statuses, subMembers, backfillHistory }) => {
        if (showSpinner) {
          this.loading = false;
        }
        this.groups = (groups.data ?? []) as BybitConnectionGroupDto[];
        this.integrationState = this.groups[0] ?? null;
        this.subMembers = subMembers.data ?? [];
        this.applyBackfillHistory(backfillHistory.data, false);
        if (!groups.isSuccess) {
          if (showSpinner) {
            this.loadError = groups.message || 'Failed to load Bybit accounts';
            this.accounts = [];
          }
          return;
        }
        const syncStatuses = (statuses.data ?? []) as SyncStatusDto[];
        const statusByAccountId = new Map<number, SyncStatusDto>(syncStatuses.map(status => [status.accountId, status]));
        this.accounts = this.groups.flatMap(group => group.subaccounts).map(account => ({
          ...account,
          lastSyncAt: statusByAccountId.get(account.accountId)?.lastSyncAt ?? null,
          errorCount: statusByAccountId.get(account.accountId)?.errorCount ?? 0,
          lastErrorMessage: statusByAccountId.get(account.accountId)?.lastErrorMessage ?? null,
        }));
      });
  }

  connect(): void {
    if (this.saving || this.discovering) return;
    if (this.isAutoPaused) {
      this.loadError = 'Bybit synchronization is paused. Review the error, disconnect Bybit, then reconnect after correcting the issue.';
      return;
    }

    this.saving = true;
    this.loadError = '';
    this.exchangeService.saveBybitIntegrationCredentials(this.apiKey, this.apiSecret, this.masterUid, this.region)
      .pipe(finalize(() => this.clearCredentialForm()), takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          if (!response.isSuccess) {
            this.saving = false;
            this.loadError = response.message;
            return;
          }
          this.testIntegrationConnection();
        },
        error: error => {
          this.saving = false;
          this.loadError = this.errorMessage(error, 'Could not save Bybit credentials');
        },
      });
  }

  discover(fromOnboarding = false): void {
    this.discovering = true;
    this.loadError = '';
    this.exchangeService.syncBybitAccounts()
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.discovering = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.saving = false;
          this.discovering = false;
          const message = this.errorMessage(error, fromOnboarding ? 'Credentials saved, but account discovery failed' : 'Account discovery failed');
          if (fromOnboarding) this.loadError = message;
          else this.toast(message);
        },
        complete: () => {
          this.saving = false;
        },
      });
  }

  private testIntegrationConnection(): void {
    this.exchangeService.testBybitIntegrationConnection()
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          if (!response.isSuccess) {
            this.saving = false;
            this.loadError = response.message || 'Bybit rejected the integration credentials';
            return;
          }
          this.discover(true);
        },
        error: error => {
          this.saving = false;
          this.loadError = this.errorMessage(error, 'Could not verify Bybit credentials');
        },
      });
  }

  disconnect(): void {
    if (!window.confirm('Disconnect Bybit? Account history remains available, but discovery and synchronization stop.\n\nAlso delete this API key in Bybit (Account > API Management) so it can no longer be used.')) return;
    this.disconnecting = true;
    this.loadError = '';
    this.exchangeService.disconnectBybit()
      .pipe(takeUntil(this.destroy$))
      .subscribe({
        next: response => {
          this.disconnecting = false;
          this.toast(response.message);
          if (response.isSuccess) this.load();
        },
        error: error => {
          this.disconnecting = false;
          this.toast(this.errorMessage(error, 'Could not disconnect Bybit'));
        },
      });
  }

  statusLabel(account: BybitAccountRow): string {
    if (account.status === 'ok') return 'Connected';
    if (account.status === 'err') return 'Needs attention';
    if (account.status === 'paused') return 'Paused';
    return 'Setup needed';
  }

  statusClasses(account: BybitAccountRow): string {
    if (account.status === 'ok') return 'bg-green-50 text-green-700 dark:bg-green-900/30 dark:text-green-300';
    if (account.status === 'err') return 'bg-red-50 text-red-700 dark:bg-red-900/30 dark:text-red-300';
    if (account.status === 'paused') return 'bg-gray-100 text-gray-600 dark:bg-gray-700 dark:text-gray-300';
    return 'bg-yellow-50 text-yellow-700 dark:bg-yellow-900/30 dark:text-yellow-300';
  }

  credentialLabel(account: BybitAccountRow): string {
    if (this.isAutoPaused && account.hasApiKey) return 'Configured before pause';
    return account.hasApiKey && account.hasApiSecret ? 'Configured' : 'Missing';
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

  private applyBackfillHistory(data: BybitBackfillHistoryResponse | null | undefined, refreshAccountsOnFinish: boolean): void {
    this.backfillHistory = data?.history ?? [];
    this.activeBackfillJobs = data?.activeJobs ?? [];
    this.activeBackfillByAccountId = new Map(this.activeBackfillJobs.map(job => [job.accountId, job]));

    if (this.activeBackfillJobs.length > 0) {
      this.hadActiveJobs = true;
      this.startBackfillPolling();
      return;
    }

    const finished = this.hadActiveJobs;
    this.hadActiveJobs = false;
    this.stopBackfillPolling();

    if (refreshAccountsOnFinish && finished) {
      this.load(false);
    }
  }

  private startBackfillPolling(): void {
    if (this.polling) return;
    this.polling = true;
    timer(BACKFILL_POLL_INTERVAL_MS, BACKFILL_POLL_INTERVAL_MS)
      .pipe(
        takeUntil(this.stopPolling$),
        takeUntil(this.destroy$),
        switchMap(() => this.exchangeService.getBybitBackfillHistory().pipe(catchError(() => of(null)))),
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
    this.masterUid = '';
  }

  private emptyBackfillHistoryResponse(): Response<BybitBackfillHistoryResponse> {
    return {
      data: { activeJob: null, activeJobs: [], history: [] },
      isSuccess: true,
      message: 'ok',
    };
  }

  private errorResponse(error: HttpErrorResponse): Response<BybitConnectionGroupDto[]> {
    return { data: [], isSuccess: false, message: this.errorMessage(error, 'Failed to load Bybit accounts') };
  }

  private errorMessage(error: HttpErrorResponse, fallback: string): string {
    return typeof error.error?.message === 'string' ? error.error.message : fallback;
  }
}
