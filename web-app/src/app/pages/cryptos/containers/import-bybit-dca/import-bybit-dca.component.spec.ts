import { ComponentFixture, TestBed } from '@angular/core/testing';
import { of, throwError } from 'rxjs';
import { ImportBybitDcaComponent } from './import-bybit-dca.component';
import { ExchangeService } from 'src/app/core/services/exchange.service';
import { ToastService } from 'src/app/core/services/toast.service';
import { BybitDcaBotImportResultDto } from 'src/app/core/models/bybit-dca-import';

describe('ImportBybitDcaComponent', () => {
  let fixture: ComponentFixture<ImportBybitDcaComponent>;
  let component: ImportBybitDcaComponent;
  let exchangeServiceSpy: jasmine.SpyObj<ExchangeService>;
  let toastServiceSpy: jasmine.SpyObj<ToastService>;

  const rawBybitJson = JSON.stringify({
    ret_code: 0,
    ret_msg: '',
    result: {
      status_code: 200,
      orders: [
        {
          investment_id: '115',
          side: 'BUY',
          execution_time: '1792879807',
          symbol: 'BTCUSDT',
          avg_price: '80000',
          executed_quantity: '0.001',
          executed_amount: '80',
          quote_coin: 'USDT',
          base_coin: 'BTC',
        },
        {
          investment_id: '114',
          side: 'BUY',
          execution_time: '1792793407',
          symbol: 'BTCUSDT',
          avg_price: '81000',
          executed_quantity: '0.001',
          executed_amount: '81',
          quote_coin: 'USDT',
          base_coin: 'BTC',
        },
      ],
      total: 2,
    },
  });

  beforeEach(async () => {
    exchangeServiceSpy = jasmine.createSpyObj<ExchangeService>('ExchangeService', [
      'importBybitDcaBotOrders',
    ]);
    toastServiceSpy = jasmine.createSpyObj<ToastService>('ToastService', [
      'showSuccess',
      'showError',
    ]);

    await TestBed.configureTestingModule({
      imports: [ImportBybitDcaComponent],
      providers: [
        { provide: ExchangeService, useValue: exchangeServiceSpy },
        { provide: ToastService, useValue: toastServiceSpy },
      ],
    }).compileComponents();

    fixture = TestBed.createComponent(ImportBybitDcaComponent);
    component = fixture.componentInstance;
    fixture.componentRef.setInput('accountId', 42);
    fixture.componentRef.setInput('accountName', 'Bybit DCA Bot');
    fixture.componentRef.setInput('currentBalance', 0);
    fixture.detectChanges();
  });

  it('parses raw Bybit JSON and computes total invested USD and earliest buy date', () => {
    component.onJsonChange(rawBybitJson);

    expect(component.parseError()).toBe('');
    const summary = component.preview();
    expect(summary).not.toBeNull();
    expect(summary!.orderCount).toBe(2);
    expect(summary!.buyCount).toBe(2);
    expect(summary!.symbols).toEqual(['BTC']);
    expect(summary!.totalInvestedUsd).toBeCloseTo(161, 6);
    expect(summary!.earliestBuyDate?.getTime()).toBe(1792793407 * 1000);
    expect(component.estimatedShortfall()).toBeCloseTo(161, 6);
  });

  it('shows parse error on malformed JSON and disables preview', () => {
    component.onJsonChange('{ invalid json');

    expect(component.preview()).toBeNull();
    expect(component.parseError()).toContain('Invalid JSON');
  });

  it('submits parsed orders with autoDeposit flag and emits result on success', () => {
    const apiResult: BybitDcaBotImportResultDto = {
      importedCount: 2,
      duplicateCount: 0,
      skippedCount: 0,
      autoDepositedAmount: 161,
      autoDepositDate: '2026-10-23T22:10:07Z',
      totalInvestedImported: 161,
      accountBalanceAfter: 0,
      skippedReasons: [],
    };
    exchangeServiceSpy.importBybitDcaBotOrders.and.returnValue(
      of({ isSuccess: true, message: 'ok', data: apiResult })
    );

    const emitted: Array<BybitDcaBotImportResultDto | null> = [];
    component.importCompleted.subscribe((value) => emitted.push(value));

    component.onJsonChange(rawBybitJson);
    component.submit();

    expect(exchangeServiceSpy.importBybitDcaBotOrders).toHaveBeenCalledWith(
      42,
      jasmine.arrayWithExactContents([
        jasmine.objectContaining({ investment_id: '115' }),
        jasmine.objectContaining({ investment_id: '114' }),
      ]),
      true
    );
    expect(toastServiceSpy.showSuccess).toHaveBeenCalled();
    expect(emitted).toEqual([apiResult]);
  });

  it('displays server error message when import fails', () => {
    exchangeServiceSpy.importBybitDcaBotOrders.and.returnValue(
      throwError(() => ({ error: { message: 'Insufficient account balance for import.' } }))
    );

    component.onJsonChange(rawBybitJson);
    component.autoDeposit.set(false);
    component.submit();

    expect(component.submitting()).toBeFalse();
    expect(component.submitError()).toBe('Insufficient account balance for import.');
  });
});
