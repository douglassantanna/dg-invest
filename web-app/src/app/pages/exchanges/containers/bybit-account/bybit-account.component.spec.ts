import { ComponentFixture, TestBed, fakeAsync, tick } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { RouterTestingModule } from '@angular/router/testing';
import { of } from 'rxjs';
import {
  BACKFILL_POLL_INTERVAL_MS,
  BybitBackfillHistoryResponse,
  ExchangeBackfillJobDto,
  formatBackfillPeriod,
  formatBackfillSummary,
} from 'src/app/core/models/bybit-backfill';
import { ExchangeService } from 'src/app/core/services/exchange.service';
import { BybitAccountComponent } from './bybit-account.component';

describe('BybitAccountComponent (async historical import)', () => {
  let fixture: ComponentFixture<BybitAccountComponent>;
  let component: BybitAccountComponent;
  let exchangeService: jasmine.SpyObj<ExchangeService>;

  const makeJob = (overrides: Partial<ExchangeBackfillJobDto> = {}): ExchangeBackfillJobDto => ({
    id: 42,
    accountId: 101,
    accountName: 'Trading account',
    exchange: 'Bybit',
    status: 'Queued',
    fromDateUtc: '2026-10-01T00:00:00Z',
    toDateUtc: '2026-12-24T12:00:00Z',
    cursorUtc: '2026-10-01T00:00:00Z',
    progressPercent: 0,
    createdAtUtc: '2026-12-24T12:00:00Z',
    startedAtUtc: null,
    updatedAtUtc: '2026-12-24T12:00:00Z',
    completedAtUtc: null,
    importedOrders: 0,
    importedDeposits: 0,
    importedWithdrawals: 0,
    importedTransfers: 0,
    totalImported: 0,
    skippedItems: 0,
    errorMessage: null,
    ...overrides,
  });

  const historyResponse = (data: BybitBackfillHistoryResponse) => of({
    data,
    isSuccess: true,
    message: '',
  });

  beforeEach(async () => {
    exchangeService = jasmine.createSpyObj<ExchangeService>('ExchangeService', [
      'getExchangeAccountDetail',
      'getExchangeTransactions',
      'getSyncLogs',
      'getBybitConnectionGroups',
      'getBybitSubMembers',
      'getBybitBackfillHistory',
      'backfillBybitAccount',
    ]);

    exchangeService.getExchangeAccountDetail.and.returnValue(of({
      data: {
        accountId: 101,
        accountName: 'Trading account',
        connections: [{
          exchangeName: 'Bybit',
          status: 'Connected',
          lastSyncAt: '2026-12-24T11:00:00Z',
          errorCount: 0,
          lastErrorMessage: null,
          hasApiKey: true,
          hasApiSecret: true,
        }],
      },
      isSuccess: true,
      message: 'ok',
    }));
    exchangeService.getExchangeTransactions.and.returnValue(of({ data: [], isSuccess: true, message: 'ok' }));
    exchangeService.getSyncLogs.and.returnValue(of({ data: [], isSuccess: true, message: 'ok' }));
    exchangeService.getBybitConnectionGroups.and.returnValue(of({ data: [], isSuccess: true, message: 'ok' }));
    exchangeService.getBybitSubMembers.and.returnValue(of({ data: [], isSuccess: true, message: 'ok' }));
    exchangeService.getBybitBackfillHistory.and.returnValue(historyResponse({
      activeJob: null,
      activeJobs: [],
      history: [],
    }));

    await TestBed.configureTestingModule({
      imports: [BybitAccountComponent, RouterTestingModule],
      providers: [
        { provide: ExchangeService, useValue: exchangeService },
        {
          provide: ActivatedRoute,
          useValue: { snapshot: { paramMap: convertToParamMap({ accountId: '101' }) } },
        },
      ],
    }).compileComponents();

    fixture = TestBed.createComponent(BybitAccountComponent);
    component = fixture.componentInstance;
  });

  afterEach(() => {
    fixture.destroy();
  });

  it('queues import without blocking, polls while active, stops on completion, and refreshes account', fakeAsync(() => {
    fixture.detectChanges();
    expect(exchangeService.getBybitBackfillHistory).toHaveBeenCalledTimes(1);

    const queuedJob = makeJob({ status: 'Queued', progressPercent: 0 });
    const runningJob = makeJob({
      status: 'Running',
      cursorUtc: '2026-11-12T00:00:00Z',
      progressPercent: 50,
      importedOrders: 6,
      totalImported: 6,
    });
    const completedJob = makeJob({
      status: 'Completed',
      cursorUtc: '2026-12-24T12:00:00Z',
      progressPercent: 100,
      completedAtUtc: '2026-12-24T12:05:00Z',
      importedOrders: 10,
      importedDeposits: 2,
      totalImported: 12,
    });

    exchangeService.backfillBybitAccount.and.returnValue(of({
      data: queuedJob,
      isSuccess: true,
      message: 'Bybit historical import queued successfully.',
    }));
    exchangeService.getBybitBackfillHistory.and.returnValues(
      historyResponse({ activeJob: runningJob, activeJobs: [runningJob], history: [runningJob] }),
      historyResponse({ activeJob: null, activeJobs: [], history: [completedJob] }),
      historyResponse({ activeJob: null, activeJobs: [], history: [completedJob] }),
    );

    component.backfillDate = '2026-10-01';
    component.backfill();

    expect(component.backfilling).toBeFalse();
    expect(component.hasActiveBackfill).toBeTrue();
    expect(component.activeBackfillJob?.status).toBe('Queued');

    // First poll: Running (50%)
    tick(BACKFILL_POLL_INTERVAL_MS);
    expect(component.activeBackfillJob?.status).toBe('Running');
    expect(component.activeBackfillJob?.progressPercent).toBe(50);

    // Second poll: Completed -> stops polling and silently reloads account details
    tick(BACKFILL_POLL_INTERVAL_MS);
    expect(component.activeBackfillJob).toBeNull();
    expect(component.hasActiveBackfill).toBeFalse();
    expect(component.backfillHistory[0].status).toBe('Completed');
    expect(exchangeService.getExchangeTransactions).toHaveBeenCalledTimes(2);

    // Further ticks must not trigger extra polling requests
    const historyCallsAfterCompletion = exchangeService.getBybitBackfillHistory.calls.count();
    tick(BACKFILL_POLL_INTERVAL_MS * 3);
    expect(exchangeService.getBybitBackfillHistory.calls.count()).toBe(historyCallsAfterCompletion);
  }));

  it('formats period and summary breakdown cleanly', () => {
    const job = makeJob({
      status: 'Completed',
      importedOrders: 8,
      importedDeposits: 1,
      importedWithdrawals: 0,
      importedTransfers: 2,
      totalImported: 11,
      skippedItems: 1,
    });

    expect(formatBackfillPeriod(job)).toBe('2026-10-01 → 2026-12-24');
    expect(formatBackfillSummary(job)).toBe('11 imported (8 orders, 1 deposit, 2 transfers) · 1 skipped');
  });
});
