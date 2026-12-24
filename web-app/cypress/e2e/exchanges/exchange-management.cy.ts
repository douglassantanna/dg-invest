describe('Exchange management', () => {
  const tokenKey = 'dg-invest-token';
  const api = '**/api/Exchange';

  const response = (data: unknown, message = 'ok') => ({
    statusCode: 200,
    body: { message, isSuccess: true, data },
  });

  const account = () => ({
    accountId: 101,
    name: 'Trading account',
    externalId: '123456',
    status: 'ok',
    hasApiKey: true,
    hasApiSecret: true,
    maskedApiKey: '....1234',
    lastVerifiedAt: 'Just now',
    isEnabled: true,
  });

  const groups = (accounts = [account()]) => response([
    {
      id: 'bybit-main',
      name: 'Main account (Bybit login)',
      subaccountCount: accounts.length,
      maxSubaccounts: 10,
      subaccounts: accounts,
    },
  ]);

  const statuses = (accounts = [account()]) => response(accounts.map(item => ({
    accountId: item.accountId,
    accountName: item.name,
    exchangeName: 'Bybit',
    status: 'Connected',
    lastSyncAt: '2026-08-19T12:00:00Z',
    lastOrderId: null,
    errorCount: 0,
    lastErrorMessage: null,
  })));

  const accountDetail = () => response({
    accountId: 101,
    accountName: 'Trading account',
    connections: [{
      exchangeName: 'Bybit',
      status: 'Connected',
      lastSyncAt: '2026-08-19T12:00:00Z',
      errorCount: 0,
      lastErrorMessage: null,
      hasApiKey: true,
      hasApiSecret: true,
    }],
  });

  const transactions = response([{
    id: 12,
    date: '2026-08-19T12:00:00Z',
    type: 'Buy',
    asset: 'BTC',
    amount: 0.25,
    price: 65000,
    fee: 0.001,
    exchangeName: 'Bybit',
    exchangeStatus: 'Filled',
    notes: 'Bybit order import',
  }]);

  const logs = response([{
    id: 'log-1',
    userId: 1,
    accountId: 101,
    exchangeName: 'Bybit',
    orderId: 'ORD-1',
    symbol: 'BTCUSDT',
    side: 'Buy',
    qty: 0.25,
    price: 65000,
    status: 'Imported',
    errorMessage: null,
    timestamp: '2026-08-19T12:00:00Z',
    importSource: 'RestPoll',
  }]);

  const subMembers = response([{
    uid: '123456',
    username: 'trading-account',
    remark: 'Trading account',
    mappedAccountName: 'Trading account',
    accountId: 101,
  }]);

  const emptyBackfillHistory = response({
    activeJob: null,
    activeJobs: [],
    history: [],
  });

  const authenticate = () => {
    cy.visit('/');
    cy.window().then(win => {
      win.localStorage.setItem(tokenKey, JSON.stringify({ jwtToken: 'auth-token' }));
    });
  };

  const visitBybit = (backfillHistory = emptyBackfillHistory) => {
    cy.intercept('GET', `${api}/bybit/connection-groups`, groups()).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, statuses()).as('syncStatus');
    cy.intercept('GET', `${api}/bybit/sub-members`, subMembers).as('subMembers');
    cy.intercept('GET', `${api}/bybit/backfill/history*`, backfillHistory).as('backfillHistory');
    authenticate();
    cy.visit('/#/exchanges/bybit');
    cy.wait('@connectionGroups');
    cy.wait('@syncStatus');
    cy.wait('@subMembers');
    cy.wait('@backfillHistory');
  };

  const visitAccount = (backfillHistory = emptyBackfillHistory) => {
    cy.intercept('GET', `${api}/101`, accountDetail()).as('accountDetail');
    cy.intercept('GET', `${api}/101/transactions?limit=20`, transactions).as('transactions');
    cy.intercept('GET', `${api}/bybit/sync-logs/101`, logs).as('syncLogs');
    cy.intercept('GET', `${api}/bybit/connection-groups`, groups()).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sub-members`, subMembers).as('subMembers');
    cy.intercept('GET', `${api}/bybit/backfill/history*`, backfillHistory).as('backfillHistory');
    authenticate();
    cy.visit('/#/exchanges/bybit/101');
    cy.wait('@accountDetail');
    cy.wait('@transactions');
    cy.wait('@syncLogs');
    cy.wait('@connectionGroups');
    cy.wait('@subMembers');
    cy.wait('@backfillHistory');
  };

  beforeEach(() => {
    cy.clearLocalStorage();
    cy.intercept('GET', `${api}/bybit/backfill/history*`, emptyBackfillHistory);
  });

  it('routes from the exchange index to the Bybit integration', () => {
    cy.intercept('GET', `${api}/accounts`, response([])).as('exchangeAccounts');
    authenticate();
    cy.visit('/#/exchanges');
    cy.wait('@exchangeAccounts');

    cy.contains('Connect exchanges').should('be.visible');
    cy.contains('Bybit').should('be.visible');
    cy.contains('Manage integration').click();

    cy.location('hash').should('eq', '#/exchanges/bybit');
  });

  it('loads exchange accounts through the exchange-agnostic account contract', () => {
    cy.intercept('GET', `${api}/accounts`, response([
      {
        accountId: 101,
        accountName: 'Trading account',
        exchangeName: 'Bybit',
        status: 'Connected',
        lastSyncAt: '2026-08-19T12:00:00Z',
        errorCount: 0,
        lastErrorMessage: null,
      },
    ])).as('exchangeAccounts');
    authenticate();
    cy.visit('/#/exchanges');
    cy.wait('@exchangeAccounts');

    cy.contains('Trading account').should('be.visible');
    cy.contains('Connected').should('be.visible');
    cy.contains('a', 'Manage account').should('have.attr', 'href', '#/exchanges/bybit/101');
  });

  it('routes unconfigured Bybit accounts to account management', () => {
    cy.intercept('GET', `${api}/accounts`, response([
      {
        accountId: 202,
        accountName: 'New trading account',
        exchangeName: 'Bybit',
        status: 'NotConfigured',
        lastSyncAt: null,
        errorCount: 0,
        lastErrorMessage: null,
      },
    ])).as('exchangeAccounts');
    authenticate();
    cy.visit('/#/exchanges');
    cy.wait('@exchangeAccounts');

    cy.contains('a', 'Manage account').should('have.attr', 'href', '#/exchanges/bybit/202');
  });

  it('runs a manual sync from the Bybit account page', () => {
    visitAccount();
    cy.intercept('POST', `${api}/bybit/sync/101`, request => {
      expect(request.body).to.deep.equal({});
      request.reply(response(null, 'Bybit account synchronized successfully'));
    }).as('manualSync');

    cy.contains('button', 'Sync now').click();
    cy.wait('@manualSync');
    cy.contains('Bybit account synchronized successfully').should('be.visible');
  });

  it('onboards Bybit, clears credential fields, discovers accounts, and routes to account management', () => {
    cy.intercept('GET', `${api}/bybit/connection-groups`, response([])).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('syncStatus');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('subMembers');
    cy.intercept('POST', `${api}/bybit/integration-credentials`, request => {
      expect(request.body).to.deep.equal({ apiKey: 'api-key', apiSecret: 'api-secret', masterUid: '10001', region: 'Global' });
      request.reply(response(null, 'Integration credentials saved successfully'));
    }).as('saveIntegrationCredentials');
    cy.intercept('POST', `${api}/bybit/test-integration-connection`, response(null, 'Bybit integration connection successful')).as('testIntegrationConnection');
    cy.intercept('POST', `${api}/bybit/sync-accounts`, response(null, 'Account discovery complete. 1 found, 1 created.')).as('discoverAccounts');
    authenticate();
    cy.visit('/#/exchanges/bybit');
    cy.wait('@connectionGroups');
    cy.wait('@syncStatus');
    cy.wait('@subMembers');
    cy.intercept('GET', `${api}/bybit/connection-groups`, groups()).as('updatedGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, statuses()).as('updatedStatuses');

    cy.get('#bybit-api-key').type('api-key');
    cy.get('#bybit-api-secret').type('api-secret');
    // Digits only: other characters are dropped, and the request still gets '10001'.
    cy.get('#bybit-master-uid').type('10 0-01a').should('have.value', '10001');
    cy.contains('button', 'Connect Bybit').click();
    cy.wait('@saveIntegrationCredentials');
    cy.get('#bybit-api-key').should('have.value', '');
    cy.get('#bybit-api-secret').should('have.value', '');
    cy.get('#bybit-master-uid').should('have.value', '');
    cy.wait('@testIntegrationConnection');
    cy.wait('@discoverAccounts');
    cy.wait('@updatedGroups');
    cy.wait('@updatedStatuses');
    cy.intercept('GET', `${api}/101`, accountDetail()).as('accountDetail');
    cy.intercept('GET', `${api}/101/transactions?limit=20`, transactions).as('transactions');
    cy.intercept('GET', `${api}/bybit/sync-logs/101`, logs).as('syncLogs');

    cy.contains('Trading account').click();
    cy.wait('@accountDetail');
    cy.location('hash').should('eq', '#/exchanges/bybit/101');
  });

  it('surfaces integration save and discovery errors without retaining secrets', () => {
    cy.intercept('GET', `${api}/bybit/connection-groups`, response([])).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('syncStatus');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('subMembers');
    cy.intercept('POST', `${api}/bybit/integration-credentials`, {
      statusCode: 503,
      body: { message: 'Key Vault is temporarily unavailable', isSuccess: false, data: 503 },
    }).as('saveIntegrationCredentials');
    authenticate();
    cy.visit('/#/exchanges/bybit');

    cy.get('#bybit-api-key').type('api-key');
    cy.get('#bybit-api-secret').type('api-secret');
    cy.get('#bybit-master-uid').type('10001');
    cy.contains('button', 'Connect Bybit').click();
    cy.wait('@saveIntegrationCredentials');
    cy.get('#bybit-api-key').should('have.value', '');
    cy.get('#bybit-api-secret').should('have.value', '');
    cy.get('#bybit-master-uid').should('have.value', '');
    cy.contains('Key Vault is temporarily unavailable').should('be.visible');
  });

  it('surfaces Bybit discovery errors after credentials are saved', () => {
    cy.intercept('GET', `${api}/bybit/connection-groups`, response([])).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('syncStatus');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('subMembers');
    cy.intercept('POST', `${api}/bybit/integration-credentials`, response(null, 'Integration credentials saved successfully')).as('saveIntegrationCredentials');
    cy.intercept('POST', `${api}/bybit/test-integration-connection`, response(null, 'Bybit integration connection successful')).as('testIntegrationConnection');
    cy.intercept('POST', `${api}/bybit/sync-accounts`, {
      statusCode: 400,
      body: { message: 'Bybit rejected the integration credentials: 10003 - API key is invalid', isSuccess: false, data: 400 },
    }).as('discoverAccounts');
    authenticate();
    cy.visit('/#/exchanges/bybit');
    cy.wait('@connectionGroups');
    cy.wait('@syncStatus');
    cy.wait('@subMembers');

    cy.get('#bybit-api-key').type('bad-key');
    cy.get('#bybit-api-secret').type('bad-secret');
    cy.get('#bybit-master-uid').type('10001');
    cy.contains('button', 'Connect Bybit').click();
    cy.wait('@saveIntegrationCredentials');
    cy.wait('@testIntegrationConnection');
    cy.wait('@discoverAccounts');

    cy.get('#bybit-api-key').should('have.value', '');
    cy.get('#bybit-api-secret').should('have.value', '');
    cy.contains('Bybit rejected the integration credentials: 10003 - API key is invalid').should('be.visible');
    cy.contains('Trading account').should('not.exist');
  });

  it('does not discover accounts when integration credential validation fails', () => {
    cy.intercept('GET', `${api}/bybit/connection-groups`, response([])).as('connectionGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('syncStatus');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('subMembers');
    cy.intercept('POST', `${api}/bybit/integration-credentials`, response(null, 'Integration credentials saved successfully')).as('saveIntegrationCredentials');
    cy.intercept('POST', `${api}/bybit/test-integration-connection`, {
      statusCode: 400,
      body: { message: 'Bybit rejected the integration credentials: 10003 - API key is invalid', isSuccess: false, data: 400 },
    }).as('testIntegrationConnection');
    cy.intercept('POST', `${api}/bybit/sync-accounts`).as('discoverAccounts');
    authenticate();
    cy.visit('/#/exchanges/bybit');
    cy.wait('@connectionGroups');
    cy.wait('@syncStatus');
    cy.wait('@subMembers');

    cy.get('#bybit-api-key').type('bad-key');
    cy.get('#bybit-api-secret').type('bad-secret');
    cy.get('#bybit-master-uid').type('10001');
    cy.contains('button', 'Connect Bybit').click();
    cy.wait('@saveIntegrationCredentials');
    cy.wait('@testIntegrationConnection');

    cy.get('@discoverAccounts.all').should('have.length', 0);
    cy.contains('Bybit rejected the integration credentials: 10003 - API key is invalid').should('be.visible');
  });

  it('disconnects Bybit through the API with confirmation and reloads the setup state', () => {
    cy.intercept('POST', `${api}/bybit/disconnect`, response(null, 'Bybit integration disconnected')).as('disconnect');
    visitBybit();
    cy.window().then(win => cy.stub(win, 'confirm').returns(true));
    cy.intercept('GET', `${api}/bybit/connection-groups`, groups([])).as('disconnectedGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('disconnectedStatuses');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('disconnectedSubMembers');

    cy.contains('button', 'Disconnect Bybit').click();
    cy.wait('@disconnect');
    cy.wait('@disconnectedGroups');
    cy.wait('@disconnectedStatuses');
    cy.wait('@disconnectedSubMembers');
    cy.contains('Bybit integration disconnected').should('be.visible');
    cy.contains('button', 'Disconnect Bybit').should('not.exist');
    cy.contains('Setup required').should('be.visible');
    cy.contains('Trading account').should('not.exist');
  });

  it('reconnects with different credentials and replaces discovered accounts', () => {
    cy.intercept('POST', `${api}/bybit/disconnect`, response(null, 'Bybit integration disconnected')).as('disconnect');
    visitBybit();
    cy.window().then(win => cy.stub(win, 'confirm').returns(true));
    cy.intercept('GET', `${api}/bybit/connection-groups`, groups([])).as('disconnectedGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, response([])).as('disconnectedStatuses');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([])).as('disconnectedSubMembers');

    cy.contains('button', 'Disconnect Bybit').click();
    cy.wait('@disconnect');
    cy.wait('@disconnectedGroups');
    cy.wait('@disconnectedStatuses');
    cy.wait('@disconnectedSubMembers');
    cy.contains('Trading account').should('not.exist');

    const newAccount = () => ({
      accountId: 202,
      name: 'New trading account',
      externalId: '999999',
      status: 'ok',
      hasApiKey: true,
      hasApiSecret: true,
      maskedApiKey: '....9999',
      lastVerifiedAt: 'Just now',
      isEnabled: true,
    });
    const newGroups = (accounts = [newAccount()]) => response([
      {
        id: 'bybit-main',
        name: 'Main account (Bybit login)',
        subaccountCount: accounts.length,
        maxSubaccounts: 10,
        subaccounts: accounts,
      },
    ]);

    cy.intercept('POST', `${api}/bybit/integration-credentials`, request => {
      expect(request.body).to.deep.equal({ apiKey: 'new-key', apiSecret: 'new-secret', masterUid: '10001', region: 'Global' });
      request.reply(response(null, 'Integration credentials saved successfully'));
    }).as('saveIntegrationCredentials');
    cy.intercept('POST', `${api}/bybit/test-integration-connection`, response(null, 'Bybit integration connection successful')).as('testIntegrationConnection');
    cy.intercept('POST', `${api}/bybit/sync-accounts`, response(null, 'Account discovery complete. 1 found, 1 created.')).as('discoverAccounts');
    cy.intercept('GET', `${api}/bybit/connection-groups`, newGroups()).as('reconnectedGroups');
    cy.intercept('GET', `${api}/bybit/sync-status`, statuses([newAccount()])).as('reconnectedStatuses');
    cy.intercept('GET', `${api}/bybit/sub-members`, response([{
      uid: '999999',
      username: 'new-trading-account',
      remark: 'New trading account',
      mappedAccountName: 'New trading account',
      accountId: 202,
    }])).as('reconnectedSubMembers');

    cy.get('#bybit-api-key').type('new-key');
    cy.get('#bybit-api-secret').type('new-secret');
    cy.get('#bybit-master-uid').type('10001');
    cy.contains('button', 'Connect Bybit').click();
    cy.wait('@saveIntegrationCredentials');
    cy.wait('@testIntegrationConnection');
    cy.wait('@discoverAccounts');
    cy.wait('@reconnectedGroups');
    cy.wait('@reconnectedStatuses');
    cy.wait('@reconnectedSubMembers');

    cy.contains('New trading account').should('be.visible');
    cy.contains('Trading account').should('not.exist');
  });

  it('rotates account credentials, clears secrets, and refreshes account state', () => {
    cy.intercept('POST', `${api}/bybit/credentials`, request => {
      expect(request.body).to.deep.equal({
        accountId: 101,
        apiKey: 'new-key',
        apiSecret: 'new-secret',
        region: 'Global',
      });
      request.reply(response(null, 'Credentials saved successfully'));
    }).as('saveCredentials');
    visitAccount();

    cy.get('#account-api-key').type('new-key');
    cy.get('#account-api-secret').type('new-secret');
    cy.contains('button', 'Save credentials').click();
    cy.wait('@saveCredentials');
    cy.get('#account-api-key').should('have.value', '');
    cy.get('#account-api-secret').should('have.value', '');
  });

  it('surfaces Bybit account test connection errors', () => {
    cy.intercept('POST', `${api}/bybit/test-connection/101`, {
      statusCode: 400,
      body: { message: 'Bybit rejected the account credentials: 10003 - API key is invalid', isSuccess: false, data: 400 },
    }).as('testConnection');
    visitAccount();

    cy.contains('button', 'Test connection').click();
    cy.wait('@testConnection');

    cy.contains('Bybit rejected the account credentials: 10003 - API key is invalid').should('be.visible');
  });

  it('supports account test, pause, mapping, logs, transactions, and removal', () => {
    cy.intercept('POST', `${api}/bybit/test-connection/101`, response(null, 'Connection successful')).as('testConnection');
    cy.intercept('POST', `${api}/bybit/toggle/101`, response({ isEnabled: false }, 'Sync paused')).as('toggleAccount');
    cy.intercept('POST', `${api}/bybit/map-account`, request => {
      expect(request.body).to.deep.equal({ accountId: 101, externalId: '123456' });
      request.reply(response(null, 'Account mapped successfully'));
    }).as('mapAccount');
    cy.intercept('DELETE', `${api}/bybit/credentials/101`, response(null, 'Subaccount removed')).as('removeAccount');
    visitAccount();
    cy.window().then(win => cy.stub(win, 'confirm').returns(true));

    cy.contains('Recent exchange transactions').should('be.visible');
    cy.contains('BTC').should('be.visible');
    cy.contains('Sync logs').should('be.visible');
    cy.contains('ORD-1').should('be.visible');

    cy.contains('button', 'Test connection').click();
    cy.wait('@testConnection');
    cy.contains('button', 'Pause sync').click();
    cy.wait('@toggleAccount');
    cy.get('select[name="externalId"]').select('123456');
    cy.contains('button', 'Map account').click();
    cy.wait('@mapAccount');
    cy.contains('button', 'Remove exchange account').click();
    cy.wait('@removeAccount');
    cy.contains('Subaccount removed').should('be.visible');
  });

  it('queues historical import asynchronously, polls live progress until completion, and shows import history', () => {
    const queuedJob = {
      id: 77,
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
    };
    const runningJob = {
      ...queuedJob,
      status: 'Running',
      cursorUtc: '2026-11-12T00:00:00Z',
      progressPercent: 50,
      startedAtUtc: '2026-12-24T12:01:00Z',
      importedOrders: 6,
      totalImported: 6,
    };
    const completedJob = {
      ...runningJob,
      status: 'Completed',
      cursorUtc: '2026-12-24T12:00:00Z',
      progressPercent: 100,
      completedAtUtc: '2026-12-24T12:03:00Z',
      importedOrders: 10,
      importedDeposits: 2,
      totalImported: 12,
      skippedItems: 1,
    };

    visitAccount();
    cy.clock();

    let pollCount = 0;
    cy.intercept('POST', `${api}/bybit/backfill/101`, request => {
      expect(request.body).to.deep.equal({ fromDate: '2026-10-01' });
      request.reply({
        statusCode: 202,
        body: { message: 'Bybit historical import queued successfully.', isSuccess: true, data: queuedJob },
      });
    }).as('queueBackfill');

    cy.intercept('GET', `${api}/bybit/backfill/history*`, request => {
      pollCount += 1;
      if (pollCount === 1) {
        request.reply(response({ activeJob: runningJob, activeJobs: [runningJob], history: [runningJob] }));
        return;
      }
      request.reply(response({ activeJob: null, activeJobs: [], history: [completedJob] }));
    }).as('pollBackfillHistory');

    cy.get('#backfill-from-date').type('2026-10-01');
    cy.contains('button', 'Import history').click();
    cy.wait('@queueBackfill');

    cy.get('[data-testid="active-backfill-banner"]').should('be.visible').and('contain', 'Queued');
    cy.contains('button', 'Import in progress').should('be.disabled');
    cy.contains('button', 'Sync now').should('be.disabled');

    cy.tick(6000);
    cy.wait('@pollBackfillHistory');
    cy.get('[data-testid="active-backfill-banner"]').should('contain', 'Importing...').and('contain', '50%');

    cy.tick(6000);
    cy.wait('@pollBackfillHistory');
    cy.get('[data-testid="active-backfill-banner"]').should('not.exist');
    cy.get('[data-testid="backfill-history-section"]')
      .should('contain', '1 run')
      .and('contain', '2026-10-01 → 2026-12-24')
      .and('contain', 'Completed')
      .and('contain', '12 imported (10 orders, 2 deposits) · 1 skipped');
    cy.contains('button', 'Sync now').should('not.be.disabled');
  });

  it('displays active import badge and consolidated import history on the Bybit integration page', () => {
    const runningJob = {
      id: 88,
      accountId: 101,
      accountName: 'Trading account',
      exchange: 'Bybit',
      status: 'Running',
      fromDateUtc: '2026-11-01T00:00:00Z',
      toDateUtc: '2026-12-24T12:00:00Z',
      cursorUtc: '2026-11-28T00:00:00Z',
      progressPercent: 42,
      createdAtUtc: '2026-12-24T12:00:00Z',
      startedAtUtc: '2026-12-24T12:01:00Z',
      updatedAtUtc: '2026-12-24T12:02:00Z',
      completedAtUtc: null,
      importedOrders: 4,
      importedDeposits: 1,
      importedWithdrawals: 0,
      importedTransfers: 0,
      totalImported: 5,
      skippedItems: 0,
      errorMessage: null,
    };
    const failedJob = {
      ...runningJob,
      id: 87,
      status: 'Failed',
      progressPercent: 15,
      completedAtUtc: '2026-12-20T10:05:00Z',
      totalImported: 0,
      importedOrders: 0,
      importedDeposits: 0,
      errorMessage: 'API key is invalid',
    };

    visitBybit(response({
      activeJob: runningJob,
      activeJobs: [runningJob],
      history: [runningJob, failedJob],
    }));

    cy.contains('Importing... · 42%').should('be.visible');
    cy.get('[data-testid="integration-backfill-history"]')
      .should('contain', 'Historical imports')
      .and('contain', '2 runs')
      .and('contain', 'Trading account')
      .and('contain', 'Failed')
      .and('contain', 'API key is invalid');
  });
});
