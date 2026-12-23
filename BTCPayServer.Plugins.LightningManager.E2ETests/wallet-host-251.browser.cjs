const assert = require('node:assert/strict');
const { randomBytes } = require('node:crypto');
const { join } = require('node:path');
const { setTimeout: delay } = require('node:timers/promises');
const { chromium } = require('./bin/Debug/net10.0/.playwright/package');

// This test registers an admin and saves settings on a fresh, disposable regtest host.
const host = 'http://127.0.0.1:49427';

async function waitForHost() {
    const deadline = Date.now() + 60_000;
    while (Date.now() < deadline) {
        const response = await fetch(`${host}/register`, {
            redirect: 'manual', signal: AbortSignal.timeout(2_000)
        }).catch(() => null);
        await response?.body?.cancel();
        if (response?.ok)
            return;

        await delay(1_000);
    }
    throw new Error('BTCPay 2.5.1 regtest host did not serve the registration page.');
}

(async () => {
    await waitForHost();
    const browser = await chromium.launch({ headless: true, timeout: 30_000 });
    try {
        const page = await browser.newPage({ locale: 'en-US' });
        page.setDefaultTimeout(15_000);
        page.setDefaultNavigationTimeout(20_000);
        await page.route('**/*', route => new URL(route.request().url()).origin === host
            ? route.continue()
            : route.abort());

        const id = randomBytes(8).toString('hex');
        const password = `Aa!9${randomBytes(20).toString('hex')}`;
        await page.goto(`${host}/register`);
        assert.equal(new URL(page.url()).origin, host);
        await page.locator('#Email').fill(`wallet-smoke-${id}@example.test`);
        await page.locator('#Password').fill(password);
        await page.locator('#ConfirmPassword').fill(password);
        await page.locator('#RegisterButton').click();
        await page.waitForURL(url => url.origin === host && url.pathname !== '/register');

        await page.goto(`${host}/stores/create`);
        const version = page.locator('footer.btcpay-footer').getByText(
            /BTCPay Server v2\.5\.1(?:\+[0-9a-f]+)?(?:\s|$)/i);
        await version.waitFor();
        console.log((await version.innerText()).trim());

        await page.locator('#Name').fill(`Wallet smoke ${id}`);
        await page.locator('#Create').click();
        await page.waitForURL(url => url.origin === host && /^\/stores\/(?!create$)[^/]+$/.test(url.pathname));
        const lightning = `${page.url()}/lightning/BTC`;
        await page.goto(`${lightning}/setup`);
        await page.locator('label[for="LightningNodeType-Custom"]').click();
        await page.locator('#ConnectionString').fill('type=lnd-rest;server=http://merchant_lnd:8080/');
        await page.locator('#page-primary').click();
        await page.getByText('BTC Lightning node updated.', { exact: true }).waitFor();

        const overview = `${lightning}/manager/overview`;
        const wallet = `${lightning}/wallet`;
        const walletHome = `${wallet}/`;
        const scope = new URL(walletHome).pathname;
        const previous = 'ln-wallet-0.2.4-' + scope;
        const legacy = 'ln-wallet-0.2.3-history-share-' + scope;
        const otherWallet = 'ln-wallet-0.2.4-/other' + scope;
        // Seed caches before registration. An unrelated cache can also hold the same URLs.
        await page.evaluate(async ({ scope, previous, legacy, otherWallet }) => {
            await caches.open(otherWallet);
            await caches.open(legacy);
            for (const name of [previous, 'other-app']) {
                const cache = await caches.open(name);
                await cache.put(scope + 'assets/wallet.js', new Response('/* stale script */'));
                await cache.put(scope + 'offline', new Response('stale offline page'));
            }
        }, { scope, previous, legacy, otherWallet });
        await page.goto(overview);
        await page.getByRole('link', { name: 'Wallet Mode settings', exact: true }).click();
        await page.locator('#Enabled').check();
        await page.getByRole('button', { name: 'Save', exact: true }).click();
        await page.getByRole('heading', { name: 'Lightning wallet', exact: true }).waitFor();
        assert.equal(page.url(), walletHome);

        await page.goto(overview);
        const openWallet = page.getByRole('link', { name: 'Open Wallet Mode', exact: true });
        assert.equal(await openWallet.getAttribute('href'), new URL(walletHome).pathname);
        await openWallet.click();
        await page.waitForURL(walletHome);
        await page.getByRole('heading', { name: 'Lightning wallet', exact: true }).waitFor();
        const balance = page.getByRole('region', { name: 'Lightning balance', exact: true });
        assert.equal(await balance.getByRole('link', { name: 'Pay', exact: true }).getAttribute('href'),
            new URL(`${wallet}/send`).pathname);
        assert.equal(await balance.getByRole('link', { name: 'Receive', exact: true }).getAttribute('href'),
            new URL(`${wallet}/receive`).pathname);
        const amount = balance.locator('[data-balance-amount]');
        await amount.waitFor();
        assert.match((await amount.innerText()).trim(), /^[\d,]+(?:\.\d{1,3})?$/);
        if (process.env.TESTS_ARTIFACTS_DIR)
            await page.screenshot({ path: join(process.env.TESTS_ARTIFACTS_DIR, 'wallet-btcpay-2.5.1.png') });

        await page.goto(`${wallet}?source=bookmark`);
        assert.equal(page.url(), `${walletHome}?source=bookmark`);
        console.log('Settings, Manager and old bookmarks open Wallet Mode within the app scope.');

        await page.waitForFunction(() => navigator.serviceWorker.controller?.state === 'activated');
        const names = await page.evaluate(() => caches.keys());
        assert.ok(!names.includes(previous) && !names.includes(legacy), 'obsolete wallet caches removed');
        assert.ok(names.includes(otherWallet) && names.includes('other-app'), 'other caches preserved');
        const scriptUrl = walletHome + 'assets/wallet.js';
        const script = await page.request.get(scriptUrl);
        assert.ok(script.ok());
        await page.context().setOffline(true);
        const fallback = await page.evaluate(async url => (await fetch(url)).text(), scriptUrl);
        assert.equal(fallback, await script.text(), 'offline script matches the installed plugin');
        await page.reload();
        await page.getByRole('heading', { name: 'You are offline', exact: true }).waitFor();
        console.log('Wallet upgrade preserves unrelated caches and serves only current offline assets.');
    } finally {
        await browser.close();
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
