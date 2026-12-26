// Checks shipped JavaScript in Chromium; native dialogs are replaced with controlled responses.
const fs = require('node:fs');
const path = require('node:path');
const assert = require('node:assert/strict');
const { chromium } = require('./bin/Debug/net10.0/.playwright/package');
const assets = path.resolve(__dirname, '../BTCPayServer.Plugins.LightningManager/Wallet/Assets');
const script = fs.readFileSync(path.join(assets, 'wallet.js'), 'utf8');
const css = '*{box-sizing:border-box}body{margin:0}' + fs.readFileSync(path.join(assets, 'wallet.css'), 'utf8');

async function checkPaymentFeedback(browser, lostResponse) {
    const expired = 'This confirmation expired. Review the payment again.';
    const page = await browser.newPage({ serviceWorkers: 'block' });
    page.setDefaultTimeout(5000);
    await page.route('https://wallet.test/**', route => route.fulfill({ contentType: 'text/html', body: `
        <div data-wallet-root="/wallet/">
            <form class="ln-wallet__confirm" data-challenge-url="/challenge" action="/execute">
                <button type="button">Confirm with passkey</button>
            </form>
            <p class="ln-wallet__payment-message" role="status"></p>
        </div>` }));
    await page.goto('https://wallet.test/wallet/send');
    await page.evaluate(expired => {
        const status = document.querySelector('[role=status]');
        window.stages = [];
        window.fetch = async url => {
            const path = new URL(url, location.href).pathname;
            window.stages.push([path, status.textContent]);
            if (window.failure === path) throw new TypeError('Failed to fetch');
            if (path === '/challenge' && window.failure === 'expired') return Response.json({ error: expired }, { status: 400 });
            if (path === '/challenge') return Response.json({ challenge: 'AQ' });
            if (window.failure === 'truncated') return new Response('{', { headers: { 'Content-Type': 'application/json' } });
            return Response.json({ error: 'Check history' }, { status: 400 });
        };
        navigator.credentials.get = async () => {
            window.stages.push(['prompt', status.textContent]);
            if (window.failure === 'cancel') throw new DOMException('Cancelled', 'NotAllowedError');
            const bytes = new ArrayBuffer(1);
            return { rawId: bytes, response: { authenticatorData: bytes, clientDataJSON: bytes, signature: bytes },
                getClientExtensionResults: () => ({}) };
        };
    }, expired);
    await page.addScriptTag({ content: script });
    const button = page.getByRole('button');
    await button.click();
    await page.getByText('Check history', { exact: true }).waitFor();
    assert.deepEqual(await page.evaluate(() => window.stages), [
        ['/challenge', 'Preparing passkey confirmation…'],
        ['prompt', 'Confirm this payment with your passkey.'],
        ['/execute', 'Submitting payment… Keep this screen open or check the history.']
    ]);
    assert.equal(await button.isEnabled(), true);
    assert.equal(await button.getAttribute('aria-busy'), null);
    async function attempt(failure, expected, lastStage) {
        await page.evaluate(value => { window.failure = value; window.stages = []; }, failure);
        await button.click();
        await page.locator('button:enabled').waitFor();
        assert.equal(await page.getByRole('status').textContent(), expected, failure);
        const stages = await page.evaluate(() => window.stages);
        assert.equal(stages.at(-1)[0], lastStage);
        assert.equal(await button.getAttribute('aria-busy'), null);
        return stages;
    }
    await attempt('expired', expired, '/challenge');
    await attempt('/challenge', 'Operation unavailable. Check the history before retrying.', '/challenge');
    await attempt('cancel', 'Passkey confirmation was cancelled. No payment was submitted.', 'prompt');

    // A retry cannot determine whether the first execute request succeeded.
    const unknown = 'Payment status is unknown. Check the history before retrying.';
    await attempt(lostResponse, unknown, '/execute');
    const retry = await attempt('expired', unknown, '/challenge');
    assert.deepEqual(retry, [['/challenge', unknown + ' Preparing passkey confirmation…']]);
    await attempt('cancel', unknown, 'prompt');
    await attempt('/challenge', unknown, '/challenge');
    await attempt('rejected', unknown, '/execute');
    await page.close();
    console.log('Payment feedback: challenge, prompt, submission and retry after', lostResponse, 'PASS');
}

(async () => {
    const browser = await chromium.launch({ headless: true });
    try {
        for (const lostResponse of ['/execute', 'truncated']) await checkPaymentFeedback(browser, lostResponse);
        for (const support of ['missing', 'denied', 'supported']) {
            const page = await browser.newPage();
            await page.addInitScript(support => {
                Object.defineProperty(navigator, 'share', { value: support === 'missing' ? undefined : async data => {
                    window.sharedData = data;
                    if (window.shareError) throw new DOMException('Test response', window.shareError);
                    await new Promise(resolve => window.finishShare = resolve);
                }});
                Object.defineProperty(navigator, 'canShare', { value: () => support !== 'denied' });
            }, support);
            await page.route('https://wallet.test/**', route => route.fulfill({ contentType: 'text/html', body: `
                <body class="ln-wallet-page"><div class="ln-wallet" data-wallet-root="/wallet/">
                <div class="ln-wallet__invoice-actions"><button class="btn btn-primary" data-clipboard-target="#wallet-invoice">Copy invoice</button>
                <button class="btn btn-secondary" data-share-invoice hidden>Share invoice</button></div>
                <p id="wallet-invoice">  lnbc1invoice  </p><p data-share-message role="status"></p></div></body>` }));
            await page.goto('https://wallet.test/wallet/operations/private-id');
            await page.addStyleTag({ content: css });
            await page.addScriptTag({ content: script });
            const share = page.locator('[data-share-invoice]');
            assert.equal(await share.isVisible(), support === 'supported');
            assert.equal(await page.locator('[data-clipboard-target]').isVisible(), true);
            if (support === 'supported') {
                await share.click();
                assert.equal(await share.isDisabled(), true);
                assert.equal(await share.getAttribute('aria-busy'), 'true');
                assert.deepEqual(await page.evaluate(() => window.sharedData), { text: 'lnbc1invoice' });
                await page.evaluate(() => window.finishShare());
                await page.waitForFunction(() => !document.querySelector('[data-share-invoice]').disabled);
                assert.equal(await share.getAttribute('aria-busy'), null);
                for (const error of ['AbortError', 'NotAllowedError']) {
                    await page.evaluate(error => window.shareError = error, error);
                    await share.click();
                    await page.waitForFunction(() => !document.querySelector('[data-share-invoice]').disabled);
                    assert.equal(await share.getAttribute('aria-busy'), null);
                    assert.equal(await page.locator('[data-share-message]').textContent(),
                        error === 'AbortError' ? '' : 'Sharing unavailable. Use Copy invoice instead.');
                }
                for (const width of [320, 390, 1280]) {
                    await page.setViewportSize({ width, height: 844 });
                    assert.equal(await page.evaluate(() => document.documentElement.scrollWidth > innerWidth), false);
                }
            }
            await page.close();
        }
        console.log('Sharing: supported/missing/denied, invoice-only payload, busy state, cancellation and errors PASS');
        const page = await browser.newPage();
        await page.addInitScript(() => { window.walletTimers = []; window.setInterval = fn => window.walletTimers.push(fn); });
        const url = 'https://wallet.test/wallet/history?direction=Incoming&state=Pending&before=cursor';
        let snapshot = 'original';
        let refreshFailed = false;
        let refreshUrl;
        await page.route('https://wallet.test/**', route => {
            if (new URL(route.request().url()).pathname.endsWith('/history/data')) {
                refreshUrl = route.request().url();
                return route.fulfill({ status: refreshFailed ? 503 : 200, json: { snapshot } });
            }
            return route.fulfill({ contentType: 'text/html', body: `<div data-wallet-root="/wallet/">
                <section data-history-url="/wallet/history/data?direction=Incoming&amp;state=Pending&amp;before=cursor"
                data-history-snapshot="original"></section><p data-history-error></p></div>` });
        });
        await page.goto(url);
        await page.addScriptTag({ content: script });
        const tick = () => page.evaluate(async () => { for (const fn of window.walletTimers) await fn(); });
        await tick();
        assert.equal(new URL(refreshUrl).search, new URL(url).search);
        refreshFailed = true;
        await tick();
        assert.match(await page.locator('[data-history-error]').textContent(), /History unavailable/);
        assert.equal(page.url(), url);
        refreshFailed = false;
        snapshot = 'settled';
        const reload = page.waitForEvent('request', request => request.isNavigationRequest());
        await tick();
        assert.equal((await reload).url(), url);
        await page.close();
        console.log('History refresh: filters/cursor preserved, failure keeps page, changed snapshot reloads same URL PASS');
    } finally { await browser.close(); }
})().catch(error => { console.error(error); process.exitCode = 1; });
