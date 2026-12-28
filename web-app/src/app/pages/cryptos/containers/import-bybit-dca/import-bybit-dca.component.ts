import { CommonModule } from '@angular/common';
import { Component, computed, inject, input, output, signal } from '@angular/core';
import { FormsModule } from '@angular/forms';
import {
  BybitDcaBotImportResultDto,
  BybitDcaBotOrderInput,
  BybitDcaBotPreviewSummary,
} from 'src/app/core/models/bybit-dca-import';
import { ExchangeService } from 'src/app/core/services/exchange.service';
import { ToastService } from 'src/app/core/services/toast.service';

@Component({
  selector: 'app-import-bybit-dca',
  standalone: true,
  imports: [CommonModule, FormsModule],
  templateUrl: './import-bybit-dca.component.html',
})
export class ImportBybitDcaComponent {
  private readonly exchangeService = inject(ExchangeService);
  private readonly toastService = inject(ToastService);

  accountId = input.required<number>();
  accountName = input<string>('');
  currentBalance = input<number>(0);

  importCompleted = output<BybitDcaBotImportResultDto | null>();

  rawJson = signal('');
  autoDeposit = signal(true);
  parseError = signal('');
  submitError = signal('');
  submitting = signal(false);
  preview = signal<BybitDcaBotPreviewSummary | null>(null);

  estimatedShortfall = computed(() => {
    const summary = this.preview();
    if (!summary) return 0;
    return Math.max(0, summary.totalInvestedUsd - (this.currentBalance() || 0));
  });

  onJsonChange(value: string): void {
    this.rawJson.set(value);
    this.submitError.set('');

    const trimmed = value.trim();
    if (!trimmed) {
      this.parseError.set('');
      this.preview.set(null);
      return;
    }

    const parsed = this.parseBybitJson(trimmed);
    if ('error' in parsed) {
      this.parseError.set(parsed.error);
      this.preview.set(null);
      return;
    }

    this.parseError.set('');
    this.preview.set(parsed.summary);
  }

  cancel(): void {
    this.importCompleted.emit(null);
  }

  submit(): void {
    const summary = this.preview();
    if (!summary || this.submitting()) return;

    this.submitting.set(true);
    this.submitError.set('');

    this.exchangeService
      .importBybitDcaBotOrders(this.accountId(), summary.orders, this.autoDeposit())
      .subscribe({
        next: (response) => {
          this.submitting.set(false);
          if (!response.isSuccess || !response.data) {
            this.submitError.set(response.message || 'Could not import DCA Bot transactions.');
            return;
          }

          const result = response.data;
          this.toastService.showSuccess(this.formatSuccessMessage(result));
          this.importCompleted.emit(result);
        },
        error: (err) => {
          this.submitting.set(false);
          const apiMessage = err?.error?.message;
          this.submitError.set(
            typeof apiMessage === 'string' && apiMessage.trim()
              ? apiMessage
              : 'Failed to import Bybit DCA Bot transactions.'
          );
        },
      });
  }

  private formatSuccessMessage(result: BybitDcaBotImportResultDto): string {
    const parts = [`Imported ${result.importedCount} DCA Bot transaction(s)`];
    if (result.duplicateCount > 0) parts.push(`${result.duplicateCount} duplicate(s) skipped`);
    if (result.skippedCount > 0) parts.push(`${result.skippedCount} invalid/unsupported skipped`);
    if (result.autoDepositedAmount > 0) {
      parts.push(`auto-deposited $${result.autoDepositedAmount.toFixed(2)}`);
    }
    return parts.join(' • ');
  }

  private parseBybitJson(
    inputText: string
  ): { summary: BybitDcaBotPreviewSummary } | { error: string } {
    let parsed: unknown;
    try {
      parsed = JSON.parse(inputText);
    } catch {
      return { error: 'Invalid JSON. Paste the full response from Bybit DCA Bot order-history.' };
    }

    const orders = this.extractOrders(parsed);
    if (!orders || orders.length === 0) {
      return {
        error: 'No orders found. Expected JSON containing "result.orders" or an "orders" array.',
      };
    }

    let buyCount = 0;
    let totalInvestedUsd = 0;
    let earliestBuySeconds: number | null = null;
    const symbols = new Set<string>();

    for (const order of orders) {
      const side = String(order.side ?? '').trim().toUpperCase();
      const baseCoin = String(order.base_coin ?? '').trim().toUpperCase();
      const quoteCoin = String(order.quote_coin ?? '').trim().toUpperCase();
      const qty = Number(order.executed_quantity);
      const price = Number(order.avg_price);
      const rawTime = Number(order.execution_time);

      if (baseCoin) symbols.add(baseCoin);

      const isUsdQuote = quoteCoin === 'USDT' || quoteCoin === 'USDC' || quoteCoin === 'USD';
      if (side === 'BUY' && isUsdQuote && Number.isFinite(qty) && qty > 0 && Number.isFinite(price) && price > 0) {
        buyCount++;
        totalInvestedUsd += qty * price;
        if (Number.isFinite(rawTime) && rawTime > 0) {
          const unixSeconds = rawTime >= 1_000_000_000_000 ? Math.floor(rawTime / 1000) : rawTime;
          if (earliestBuySeconds === null || unixSeconds < earliestBuySeconds) {
            earliestBuySeconds = unixSeconds;
          }
        }
      }
    }

    return {
      summary: {
        orderCount: orders.length,
        buyCount,
        symbols: [...symbols],
        totalInvestedUsd,
        earliestBuyDate: earliestBuySeconds !== null ? new Date(earliestBuySeconds * 1000) : null,
        orders,
      },
    };
  }

  private extractOrders(payload: unknown): BybitDcaBotOrderInput[] | null {
    if (!payload || typeof payload !== 'object') return null;

    if (Array.isArray(payload)) {
      return payload as BybitDcaBotOrderInput[];
    }

    const record = payload as Record<string, unknown>;
    if (Array.isArray(record['orders'])) {
      return record['orders'] as BybitDcaBotOrderInput[];
    }

    const result = record['result'];
    if (result && typeof result === 'object' && Array.isArray((result as Record<string, unknown>)['orders'])) {
      return (result as Record<string, unknown>)['orders'] as BybitDcaBotOrderInput[];
    }

    return null;
  }
}
