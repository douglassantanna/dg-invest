import { HttpClient, HttpParams } from '@angular/common/http';
import { inject, Injectable } from '@angular/core';
import { Observable } from 'rxjs';
import { environment } from 'src/environments/environment.development';
import { silentHttpContext } from '../interceptors/loading.interceptor';
import { Response } from '../models/response';
import { SyncStatusDto } from '../models/sync-status';
import { SyncLogEntry } from '../models/sync-log-entry';
import { BybitSubMemberDto } from '../models/bybit-sub-member';
import { CredentialsStatusDto } from '../models/credentials-status';
import { BybitConnectionGroupDto } from '../models/bybit-connection-group';
import { BybitBackfillHistoryResponse, ExchangeBackfillJobDto } from '../models/bybit-backfill';
import { BybitDcaBotImportResultDto, BybitDcaBotOrderInput } from '../models/bybit-dca-import';
import { ExchangeAccountDetailDto, ExchangeAccountDto, ExchangeTransactionDto } from '../models/exchange-account';

const url = `${environment.apiUrl}/Exchange`;

@Injectable({ providedIn: 'root' })
export class ExchangeService {
  private http = inject(HttpClient);

  saveBybitIntegrationCredentials(apiKey: string, apiSecret: string, masterUid: string, region: 'Global' | 'Eu' = 'Global'): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/integration-credentials`, { apiKey, apiSecret, masterUid, region });
  }

  testBybitIntegrationConnection(): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/test-integration-connection`, {});
  }

  saveBybitCredentials(accountId: number, apiKey: string, apiSecret: string, name?: string, externalId?: string, region: 'Global' | 'Eu' = 'Global'): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/credentials`, { accountId, apiKey, apiSecret, name, externalId, region });
  }

  getExchangeAccounts(): Observable<Response<ExchangeAccountDto[]>> {
    return this.http.get<Response<ExchangeAccountDto[]>>(`${url}/accounts`);
  }

  getExchangeAccountDetail(accountId: number, silent = false): Observable<Response<ExchangeAccountDetailDto>> {
    return this.http.get<Response<ExchangeAccountDetailDto>>(`${url}/${accountId}`, this.requestOptions(silent));
  }

  getExchangeTransactions(accountId: number, limit = 20, silent = false): Observable<Response<ExchangeTransactionDto[]>> {
    return this.http.get<Response<ExchangeTransactionDto[]>>(`${url}/${accountId}/transactions`, {
      params: new HttpParams().set('limit', limit),
      ...this.requestOptions(silent),
    });
  }

  disconnectBybit(): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/disconnect`, {});
  }

  syncBybitAccounts(): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/sync-accounts`, {});
  }

  syncBybitAccount(accountId: number): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/sync/${accountId}`, {});
  }

  backfillBybitAccount(accountId: number, fromDate: string): Observable<Response<ExchangeBackfillJobDto>> {
    return this.http.post<Response<ExchangeBackfillJobDto>>(`${url}/bybit/backfill/${accountId}`, { fromDate });
  }

  getBybitBackfillHistory(accountId?: number, limit = 50, silent = false): Observable<Response<BybitBackfillHistoryResponse>> {
    let params = new HttpParams().set('limit', limit);
    if (accountId !== undefined) {
      params = params.set('accountId', accountId);
    }
    return this.http.get<Response<BybitBackfillHistoryResponse>>(`${url}/bybit/backfill/history`, {
      params,
      ...this.requestOptions(silent),
    });
  }

  importBybitDcaBotOrders(
    accountId: number,
    orders: BybitDcaBotOrderInput[],
    autoDeposit: boolean
  ): Observable<Response<BybitDcaBotImportResultDto>> {
    return this.http.post<Response<BybitDcaBotImportResultDto>>(
      `${url}/bybit/dca-bot/import/${accountId}`,
      { orders, autoDeposit }
    );
  }

  getBybitSubMembers(silent = false): Observable<Response<BybitSubMemberDto[]>> {
    return this.http.get<Response<BybitSubMemberDto[]>>(`${url}/bybit/sub-members`, this.requestOptions(silent));
  }

  mapBybitAccount(accountId: number, externalId: string): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/map-account`, { accountId, externalId });
  }

  getCredentialsStatus(): Observable<Response<CredentialsStatusDto[]>> {
    return this.http.get<Response<CredentialsStatusDto[]>>(`${url}/bybit/credentials-status`);
  }

  deleteCredentials(accountId: number): Observable<Response<any>> {
    return this.http.delete<Response<any>>(`${url}/bybit/credentials/${accountId}`);
  }

  getSyncStatuses(silent = false): Observable<Response<SyncStatusDto[]>> {
    return this.http.get<Response<SyncStatusDto[]>>(`${url}/bybit/sync-status`, this.requestOptions(silent));
  }

  getSyncLogs(accountId: number, date?: string, silent = false): Observable<Response<SyncLogEntry[]>> {
    let params = new HttpParams();
    if (date) params = params.set('date', date);
    return this.http.get<Response<SyncLogEntry[]>>(`${url}/bybit/sync-logs/${accountId}`, {
      params,
      ...this.requestOptions(silent),
    });
  }

  getBybitConnectionGroups(silent = false): Observable<Response<BybitConnectionGroupDto[]>> {
    return this.http.get<Response<BybitConnectionGroupDto[]>>(`${url}/bybit/connection-groups`, this.requestOptions(silent));
  }

  testBybitConnection(accountId: number): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/test-connection/${accountId}`, {});
  }

  toggleBybitAccount(accountId: number): Observable<Response<any>> {
    return this.http.post<Response<any>>(`${url}/bybit/toggle/${accountId}`, {});
  }

  renameBybitAccount(accountId: number, name: string): Observable<Response<any>> {
    return this.http.put<Response<any>>(`${url}/bybit/name/${accountId}`, { name });
  }

  private requestOptions(silent: boolean) {
    return silent ? { context: silentHttpContext() } : {};
  }
}
