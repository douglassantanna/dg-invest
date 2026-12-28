export interface BybitDcaBotOrderInput {
  investment_id: string;
  side: string;
  execution_time: string;
  symbol: string;
  avg_price: string;
  executed_quantity: string;
  executed_amount?: string;
  quote_coin: string;
  base_coin: string;
}

export interface BybitDcaBotImportResultDto {
  importedCount: number;
  duplicateCount: number;
  skippedCount: number;
  autoDepositedAmount: number;
  autoDepositDate: string | null;
  totalInvestedImported: number;
  accountBalanceAfter: number;
  skippedReasons: string[];
}

export interface BybitDcaBotPreviewSummary {
  orderCount: number;
  buyCount: number;
  symbols: string[];
  totalInvestedUsd: number;
  earliestBuyDate: Date | null;
  orders: BybitDcaBotOrderInput[];
}
