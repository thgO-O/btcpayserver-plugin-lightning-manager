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

async function checkActionFeedback(page, walletHome) {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.emulateMedia({ reducedMotion: 'reduce' });
    await page.goto(walletHome + 'history?direction=Incoming');
    const clear = page.locator('.ln-wallet__history-filters a');
    await clear.evaluate(link => link.dispatchEvent(Object.assign(new Event('click', { bubbles: true }), { button: 0 })));
    await page.waitForFunction(() => document.querySelector('.ln-wallet__history-filters a[aria-busy=true]'));
    assert.equal(await clear.evaluate(link => getComputedStyle(link).textDecorationLine), 'underline',
        'a text button retains visible feedback without motion');

    await page.goto(walletHome + 'receive');
    const tab = page.locator('.ln-wallet__nav a[href$="/history"]');
    const status = page.locator('[data-wallet-navigation-status]');
    const button = page.locator('#wallet-content button[type="submit"]');
    await button.tap();
    assert.equal(await status.textContent(), '', 'invalid form stays idle');
    await page.evaluate(() => document.addEventListener('click', event => event.preventDefault(), { once: true }));
    await tab.tap();
    await page.evaluate(() => new Promise(resolve => setTimeout(resolve)));
    assert.equal(await status.textContent(), '', 'a later listener can cancel navigation');

    // Use the rendered controls without leaving the page while checking intermediate states.
    const label = tab.getByText('History');
    const logo = tab.locator('.ln-wallet__busy-logo');
    assert.equal(await logo.isVisible(), false);
    const before = await label.boundingBox();
    await tab.evaluate(link => link.dispatchEvent(Object.assign(new Event('click', { bubbles: true }), { button: 0 })));
    await logo.waitFor();
    assert.equal(await status.textContent(), 'Opening History…');
    assert.equal(await status.evaluate(p => p.classList.contains('visually-hidden')), true);
    assert.deepEqual(await label.boundingBox(), before, 'the tab label stays in place');
    assert.equal(await tab.locator('.icon').isVisible(), false);
    assert.equal(await logo.isVisible(), true);
    assert.equal(await logo.locator('use').isVisible(), true, 'static B for reduced motion');
    assert.equal(await logo.locator('g').isVisible(), false);
    await page.emulateMedia({ reducedMotion: 'no-preference' });
    assert.equal(await logo.locator('use').isVisible(), false);
    assert.equal(await logo.locator('g').isVisible(), true);
    // Seeking the SVG clock alone can hide a missed first cycle on a newly inserted SVG.
    await page.waitForFunction(() => {
        const stroke = document.querySelector('.ln-wallet__busy-logo polyline').animatedPoints;
        return stroke[0].y > stroke[1].y;
    }, null, { timeout: 1500 });
    // Sample the SVG clock directly so test timing is independent of the browser's frame rate.
    const shapes = await logo.evaluate(svg => {
        svg.pauseAnimations();
        const animation = svg.querySelector('animate');
        const start = animation.getStartTime();
        const duration = animation.getSimpleDuration();
        return [start, start + duration / 2, start + duration].map(time => {
            svg.setCurrentTime(time);
            return Array.from(svg.querySelectorAll('polyline'), line =>
                Array.from(line.animatedPoints, point => [Math.round(point.x), Math.round(point.y)]));
        });
    });
    assert.equal(shapes[0].length, 2);
    shapes[0].forEach((stroke, index) => assert.notDeepEqual(stroke, shapes[1][index], 'both strokes must fold'));
    assert.deepEqual(shapes[0], shapes[2], 'the same strokes return to the B');
    await page.emulateMedia({ reducedMotion: 'reduce' });
    // The previous request is aborted after the user has clicked the next tab.
    const next = page.locator('.ln-wallet__nav a[href$="/send"]');
    await next.evaluate(link => {
        link.dispatchEvent(Object.assign(new Event('click', { bubbles: true }), { button: 0 }));
        navigation.dispatchEvent(new Event('navigateerror'));
    });
    await page.evaluate(() => new Promise(resolve => setTimeout(resolve)));
    assert.equal(await next.locator('.ln-wallet__busy-logo').isVisible(), true);
    assert.equal(await logo.count(), 0);
    assert.equal(await status.textContent(), 'Opening Pay…');
    await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
    assert.equal(await next.locator('.icon').isVisible(), true);
    assert.equal(await next.locator('.ln-wallet__busy-logo').count(), 0);
    assert.equal(await status.textContent(), '');

    await page.fill('#amountSats', '1000');
    const submit = (times = 1) => button.evaluate((submitter, times) => Array.from({ length: times }, () =>
        submitter.form.dispatchEvent(new SubmitEvent('submit', { bubbles: true, cancelable: true, submitter }))), times);
    const recovery = page.locator('[data-wallet-recovery]');
    await page.evaluate(() => document.addEventListener('submit', event => event.preventDefault(), { once: true }));
    assert.deepEqual(await submit(), [false]);
    await page.evaluate(() => new Promise(resolve => setTimeout(resolve)));
    assert.equal(await recovery.isVisible(), false, 'a prevented submit never reached the server');
    assert.deepEqual(await submit(2), [true, false], 'duplicate POST is blocked even before the next paint');
    await page.locator('[data-wallet-busy]').waitFor({ state: 'visible' });
    assert.equal(await button.getAttribute('aria-busy'), 'true');
    assert.equal(await page.locator('.ln-wallet__idle').isVisible(), false);
    assert.equal(await status.textContent(), 'Creating invoice…');
    await tab.evaluate(link => link.dispatchEvent(Object.assign(new Event('click', { bubbles: true }), { button: 0 })));
    await logo.waitFor();
    assert.deepEqual(await submit(), [false], 'switching to a tab cannot release the POST guard');
    assert.equal(await recovery.isVisible(), true);
    assert.equal(await recovery.locator('a').getAttribute('href'), new URL(walletHome + 'history').pathname);
    await page.evaluate(() => navigation.dispatchEvent(new Event('navigateerror')));
    assert.equal(await tab.getAttribute('aria-busy'), null);
    assert.equal(await logo.count(), 0);
    assert.equal(await tab.locator('.icon').isVisible(), true);
    assert.equal(await status.textContent(), '');
    assert.deepEqual(await submit(), [false], 'cancelling a navigation cannot undo a POST');
    await page.evaluate(() => window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true })));
    assert.deepEqual(await submit(), [false], 'restoring a page cannot undo a POST');

    // Interrupt the POST itself while the submit button still owns the feedback.
    for (const interruption of ['navigateerror', 'timeout']) {
        if (interruption === 'timeout') {
            await page.addInitScript(() => Object.defineProperty(window, 'navigation', { value: undefined }));
            await page.clock.install();
        }
        await page.goto(walletHome + 'receive');
        await page.fill('#amountSats', '1000');
        assert.deepEqual(await submit(), [true]);
        await page.locator('[data-wallet-busy]').waitFor({ state: 'visible' });
        assert.equal(await recovery.isVisible(), false);
        if (interruption === 'timeout') await page.clock.fastForward(31000);
        else await page.evaluate(() => navigation.dispatchEvent(new Event('navigateerror')));
        assert.deepEqual(await submit(), [false], `${interruption} cannot make a POST safe to repeat`);
        assert.equal(await button.getAttribute('aria-busy'), null);
        assert.equal(await button.isDisabled(), true);
        assert.equal(await page.locator('.ln-wallet__idle').isVisible(), true);
        assert.equal(await status.textContent(), '');
        assert.equal(await recovery.isVisible(), true);
        assert.match(await recovery.innerText(), /Check the history before trying again/);
    }
    console.log('Wallet feedback: validation, tab switching, animation, cancellation, recovery and duplicate POST protection PASS');
}

(async () => {
    await waitForHost();
    const browser = await chromium.launch({ headless: true, timeout: 30_000 });
    try {
        const page = await browser.newPage({ locale: 'en-US', hasTouch: true });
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
        await page.context().setOffline(false);
        await checkActionFeedback(page, walletHome);
    } finally {
        await browser.close();
    }
})().catch(error => {
    console.error(error);
    process.exitCode = 1;
});
