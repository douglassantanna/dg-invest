import { HttpRequest, HttpResponse } from '@angular/common/http';
import { ComponentFixture, TestBed, fakeAsync, tick } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { RouterTestingModule } from '@angular/router/testing';
import { Subject, of, throwError } from 'rxjs';
import {
  loadingInterceptor,
  silentHttpContext,
} from 'src/app/core/interceptors/loading.interceptor';
import { LoadingService } from 'src/app/core/services/loading.service';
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

  it('cancels in-flight polling requests on destroy without restarting polling', fakeAsync(() => {
    const activeJob = makeJob({ status: 'Running', progressPercent: 25 });
    const inFlightPoll$ = new Subject<{ data: BybitBackfillHistoryResponse; isSuccess: boolean; message: string }>();
    let unsubscribed = false;

    exchangeService.getBybitBackfillHistory.and.returnValues(
      historyResponse({ activeJob, activeJobs: [activeJob], history: [activeJob] }),
      inFlightPoll$.pipe() as any,
    );

    const originalSubscribe = inFlightPoll$.subscribe.bind(inFlightPoll$);
    spyOn(inFlightPoll$, 'subscribe').and.callFake((...args: any[]) => {
      const sub = (originalSubscribe as any)(...args);
      sub.add(() => { unsubscribed = true; });
      return sub;
    });

    fixture.detectChanges();
    tick(BACKFILL_POLL_INTERVAL_MS);
    expect(exchangeService.getBybitBackfillHistory).toHaveBeenCalledWith(101, 50, true);

    fixture.destroy();
    expect(unsubscribed).toBeTrue();

    inFlightPoll$.next({
      data: { activeJob, activeJobs: [activeJob], history: [activeJob] },
      isSuccess: true,
      message: '',
    });
    const callsAtDestroy = exchangeService.getBybitBackfillHistory.calls.count();
    tick(BACKFILL_POLL_INTERVAL_MS * 3);
    expect(exchangeService.getBybitBackfillHistory.calls.count()).toBe(callsAtDestroy);
  }));

  it('preserves active backfill state and polling when history reload fails transiently', fakeAsync(() => {
    const runningJob = makeJob({ status: 'Running', progressPercent: 40 });
    exchangeService.getBybitBackfillHistory.and.returnValues(
      historyResponse({ activeJob: runningJob, activeJobs: [runningJob], history: [runningJob] }),
      throwError(() => new Error('transient network error')),
      historyResponse({ activeJob: runningJob, activeJobs: [runningJob], history: [runningJob] }),
    );

    fixture.detectChanges();
    expect(component.activeBackfillJob?.id).toBe(runningJob.id);

    component.load();
    expect(component.activeBackfillJob?.id).toBe(runningJob.id);
    expect(component.hasActiveBackfill).toBeTrue();

    tick(BACKFILL_POLL_INTERVAL_MS);
    expect(exchangeService.getBybitBackfillHistory).toHaveBeenCalledTimes(3);
    fixture.destroy();
  }));

  it('skips the global loading overlay when silentHttpContext is attached', () => {
    const loadingService = TestBed.inject(LoadingService);
    const showSpy = spyOn(loadingService, 'show');
    const hideSpy = spyOn(loadingService, 'hide');

    const silentReq = new HttpRequest('GET', '/api/Exchange/bybit/backfill/history', {
      context: silentHttpContext(),
    });
    TestBed.runInInjectionContext(() =>
      loadingInterceptor(silentReq, () => of(new HttpResponse({ status: 200 })))
    ).subscribe();

    expect(showSpy).not.toHaveBeenCalled();
    expect(hideSpy).not.toHaveBeenCalled();

    const normalReq = new HttpRequest('GET', '/api/Exchange/101');
    TestBed.runInInjectionContext(() =>
      loadingInterceptor(normalReq, () => of(new HttpResponse({ status: 200 })))
    ).subscribe();

    expect(showSpy).toHaveBeenCalledTimes(1);
    expect(hideSpy).toHaveBeenCalledTimes(1);
  });
});
