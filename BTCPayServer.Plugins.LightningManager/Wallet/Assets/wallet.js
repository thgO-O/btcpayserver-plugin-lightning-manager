'use strict';
(() => {
    const wallet = document.querySelector('[data-wallet-root]');
    if (!wallet) return;
    const root = wallet.dataset.walletRoot;
    const messages = JSON.parse(wallet.dataset.messages || '{}');
    const t = key => messages[key] ?? key;
    const navigationStatus = document.querySelector('[data-wallet-navigation-status]');
    if (navigationStatus) {
        const tabFeedback = wallet.querySelector('#wallet-tab-feedback');
        // A navigation can be interrupted after the server has received the POST.
        const submittedForms = new WeakSet();
        let pendingControl = null;
        let queuedEvent = null;
        let resetTimer = 0;
        const sameWindow = target => !target || target.toLowerCase() === '_self';
        const sameDocument = url => url.href.split('#')[0] === location.href.split('#')[0];
        // A submitter attribute, even when empty, overrides the form's own value.
        const submitterValue = (submitter, name, fallback) => submitter?.hasAttribute(name) ? submitter.getAttribute(name) : fallback;
        function setStatus(text) { if (navigationStatus.textContent !== text) navigationStatus.textContent = text; }
        function showRecovery(form) {
            const notice = form.querySelector('[data-wallet-recovery]');
            if (notice) notice.hidden = false;
            const button = form.querySelector('button[type="submit"]');
            if (button) button.disabled = true;
        }
        function clearActiveNavigation() {
            clearTimeout(resetTimer);
            if (submittedForms.has(pendingControl?.form)) showRecovery(pendingControl.form);
            const label = pendingControl?.querySelector('[data-wallet-busy]');
            if (label) label.hidden = true;
            pendingControl?.querySelector('.ln-wallet__busy-logo')?.remove();
            pendingControl?.removeAttribute('aria-busy');
            pendingControl = null;
            setStatus('');
        }
        // Wait one task so listeners later in the propagation path can still cancel the navigation.
        function queueNavigation(event, control, status, postForm = null) {
            if (postForm) submittedForms.add(postForm);
            queuedEvent = event;
            setTimeout(() => {
                // Only a cancelled submit event proves that the POST never left this page.
                if (postForm && event.defaultPrevented) submittedForms.delete(postForm);
                if (queuedEvent !== event) {
                    if (postForm && !event.defaultPrevented) showRecovery(postForm);
                    return;
                }
                queuedEvent = null;
                if (event.defaultPrevented) return;
                clearActiveNavigation();
                pendingControl = control;
                pendingControl.setAttribute('aria-busy', 'true');
                if (tabFeedback) control.querySelector('.ln-wallet__tab-icon')?.append(tabFeedback.content.cloneNode(true));
                const label = control.querySelector('[data-wallet-busy]');
                if (label) label.hidden = false;
                setStatus(label?.textContent || status || t('Loading…'));
                // Stop the animation and offer recovery without allowing a second POST.
                if (postForm || !window.navigation) resetTimer = setTimeout(clearActiveNavigation, 30000);
            });
        }
        wallet.addEventListener('click', event => {
            if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey) return;
            const link = event.target.closest('a[href]');
            if (!link || link.hasAttribute('download') || link.getAttribute('aria-disabled') === 'true' || !sameWindow(link.target)) return;
            const url = new URL(link.href);
            if (url.origin !== location.origin || !['http:', 'https:'].includes(url.protocol)) return;
            if (sameDocument(url) && link.href.includes('#')) return;
            const destination = link.dataset.walletDestination;
            queueNavigation(event, link, destination && t('Opening {0}…').replace('{0}', destination));
        });
        wallet.addEventListener('submit', event => {
            const form = event.target;
            const submitter = event.submitter;
            if (event.defaultPrevented || form.matches('.ln-wallet__confirm')) return;
            const method = submitterValue(submitter, 'formmethod', form.method).toLowerCase();
            if (method === 'dialog') return;
            if (!sameWindow(submitterValue(submitter, 'formtarget', form.getAttribute('target')))) return;
            const action = new URL(submitter?.hasAttribute('formaction') ? submitter.formAction : form.action);
            if (action.origin !== location.origin || !['http:', 'https:'].includes(action.protocol)) return;
            const isPost = method === 'post';
            if (isPost && submittedForms.has(form)) {
                event.preventDefault();
                return;
            }
            queueNavigation(event, submitter || form.querySelector('button[type="submit"]') || form, form.dataset.walletStatus, isPost ? form : null);
        });
        // Back/forward can restore this document from the BFCache with its pending UI still visible.
        window.addEventListener('pageshow', () => {
            queuedEvent = null;
            clearActiveNavigation();
        });
        // A new click can already be queued when the browser aborts the previous navigation.
        window.navigation?.addEventListener('navigateerror', clearActiveNavigation);
    }
    let fiatRate = null;
    let fiatFormat = null;
    let fiatDigits = 0;
    const feeUnit = document.querySelector('select[name="feeUnit"]');
    function renderFiat(element) {
        const input = element.dataset.fiatInput ? document.getElementById(element.dataset.fiatInput) : null;
        const raw = input && element.dataset.fiatInput === 'maxFeeSats' && feeUnit?.value === 'percent'
            ? '' : input ? input.value : element.dataset.fiatSats;
        const sats = typeof raw === 'string' && raw.trim() !== '' ? Number(raw) : NaN;
        const value = sats / 100000000 * fiatRate;
        if (!fiatFormat || !Number.isFinite(sats) || sats < 0 || !Number.isFinite(value) || (input && !input.validity.valid)) {
            if (element.textContent !== '') element.textContent = '';
            if (!element.hidden) element.hidden = true;
            return;
        }
        // A positive sub-cent amount must not appear to be worth exactly zero.
        const unit = 10 ** -fiatDigits;
        const text = value > 0 && value < unit
            ? '≈ < ' + fiatFormat.format(unit) : '≈ ' + fiatFormat.format(value);
        if (element.textContent !== text) element.textContent = text;
        if (element.hidden) element.hidden = false;
    }
    const fiatElements = document.querySelectorAll('[data-fiat-sats], [data-fiat-input]');
    fiatElements.forEach(element => {
        if (element.dataset.fiatInput) document.getElementById(element.dataset.fiatInput)?.addEventListener('input', () => renderFiat(element));
    });
    feeUnit?.addEventListener('change', () => fiatElements.forEach(renderFiat));
    const fiatNote = document.querySelector('[data-fiat-url]');
    let fiatRunning = false;
    async function refreshFiat() {
        if (!fiatNote || !fiatElements.length || document.hidden || fiatRunning) return;
        fiatRunning = true;
        const controller = new AbortController();
        const timer = setTimeout(() => controller.abort(), 5000);
        try {
            const response = await fetch(fiatNote.dataset.fiatUrl, { headers: { Accept: 'application/json' },
                credentials: 'same-origin', cache: 'no-store', signal: controller.signal });
            if (!response.ok || response.redirected) throw new Error();
            const data = await response.json();
            if (data.available !== true || typeof data.rate !== 'number' || !Number.isFinite(data.rate) || data.rate <= 0 ||
                !Number.isInteger(data.divisibility) || data.divisibility < 0 || data.divisibility > 20 ||
                typeof data.currency !== 'string' || !/^[A-Z]{3}$/.test(data.currency)) throw new Error();
            fiatFormat = new Intl.NumberFormat(wallet.dataset.fiatLocale || navigator.language, { style: 'currency', currency: data.currency,
                currencyDisplay: 'code', minimumFractionDigits: data.divisibility, maximumFractionDigits: data.divisibility });
            fiatRate = data.rate;
            fiatDigits = data.divisibility;
            const note = t('Estimates at current {0} quote. Payments in sats.').replace('{0}', data.currency);
            if (fiatNote.textContent !== note) fiatNote.textContent = note;
        } catch {
            fiatRate = null;
            fiatFormat = null;
            const note = t('Fiat estimates unavailable. Payments are in sats.');
            if (fiatNote.textContent !== note) fiatNote.textContent = note;
        } finally {
            clearTimeout(timer);
            fiatElements.forEach(renderFiat);
            fiatRunning = false;
        }
    }
    if (fiatNote && fiatElements.length) refreshFiat();
    else if (fiatNote) fiatNote.hidden = true;
    if ('serviceWorker' in navigator && window.isSecureContext) {
        navigator.serviceWorker.register(root + 'worker.js', { scope: root }).catch(() => {});
    }
    const dates = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium', timeStyle: 'short' });
    document.querySelectorAll('time[data-local-time]').forEach(time => {
        const date = new Date(time.dateTime);
        if (Number.isNaN(date.getTime())) return;
        time.textContent = dates.format(date);
        time.title = date.toISOString().replace('T', ' ');
    });
    const fromBase64 = s => Uint8Array.from(atob(s.replace(/-/g, '+').replace(/_/g, '/')), c => c.charCodeAt(0));
    const toBase64 = data => btoa(String.fromCharCode(...new Uint8Array(data))).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    class UnknownPaymentError extends Error {}
    async function post(url, form, executingPayment = false) {
        const failure = () => executingPayment
            ? new UnknownPaymentError(t('Payment status is unknown. Check the history before retrying.'))
            : new Error(t('Operation unavailable. Check the history before retrying.'));
        let response, data;
        try {
            response = await fetch(url, { method: 'POST', body: form, headers: { Accept: 'application/json' }, cache: 'no-store', credentials: 'same-origin' });
            if (!response.redirected && response.headers.get('content-type')?.includes('application/json')) data = await response.json();
        } catch {
            throw failure();
        }
        if (response.redirected || (response.status === 401 && !data?.error)) throw new Error(t('Sign in again, then check the history before retrying.'));
        if (!response.ok && data?.error) throw new Error(data.error);
        if (!response.ok || !data || (executingPayment && !data.url)) throw failure();
        return data;
    }
    const paymentForm = document.querySelector('.ln-wallet__confirm');
    if (paymentForm) {
        const button = paymentForm.querySelector('button');
        const message = document.querySelector('.ln-wallet__payment-message');
        // A failed retry says nothing about an earlier payment whose response was lost.
        let unknownPaymentMessage = '';
        function showProgress(key) {
            message.textContent = unknownPaymentMessage ? unknownPaymentMessage + ' ' + t(key) : t(key);
        }
        button.addEventListener('click', async () => {
            button.disabled = true;
            button.setAttribute('aria-busy', 'true');
            showProgress('Preparing passkey confirmation…');
            try {
                if (!window.isSecureContext || !navigator.credentials) throw new Error(t('A secure connection and passkey support are required.'));
                const form = new FormData(paymentForm);
                const publicKey = await post(paymentForm.dataset.challengeUrl, form);
                publicKey.challenge = fromBase64(publicKey.challenge);
                if (publicKey.allowCredentials) publicKey.allowCredentials = publicKey.allowCredentials.map(c => ({ ...c, id: fromBase64(c.id) }));
                showProgress('Confirm this payment with your passkey.');
                const credential = await navigator.credentials.get({ publicKey });
                if (!credential) throw new Error(t('Passkey confirmation was cancelled. No payment was submitted.'));
                form.set('assertion', JSON.stringify({
                    id: credential.id, rawId: toBase64(credential.rawId), type: credential.type,
                    response: {
                        authenticatorData: toBase64(credential.response.authenticatorData),
                        clientDataJSON: toBase64(credential.response.clientDataJSON), signature: toBase64(credential.response.signature),
                        userHandle: credential.response.userHandle ? toBase64(credential.response.userHandle) : null
                    }, extensions: credential.getClientExtensionResults()
                }));
                showProgress('Submitting payment… Keep this screen open or check the history.');
                const result = await post(paymentForm.action, form, true);
                window.location.assign(result.url);
            } catch (error) {
                if (error instanceof UnknownPaymentError) unknownPaymentMessage = error.message;
                const reason = error.name === 'NotAllowedError' ? t('Passkey confirmation was cancelled. No payment was submitted.') : error.message;
                message.textContent = unknownPaymentMessage || reason;
                button.disabled = false;
                button.removeAttribute('aria-busy');
            }
        });
    }
    const scan = document.querySelector('.ln-wallet__scan');
    if (scan && typeof initCameraScanningApp === 'function') {
        initCameraScanningApp(t('Scan a Lightning invoice'), value => {
            document.querySelector('[name=bolt11]').value = value.trim().replace(/^lightning:/i, '');
        }, 'wallet-scan-modal', true);
        scan.addEventListener('click', () => bootstrap.Modal.getOrCreateInstance(document.getElementById('wallet-scan-modal')).show());
    }
    const shareInvoice = document.querySelector('[data-share-invoice]');
    const invoice = document.getElementById('wallet-invoice');
    if (shareInvoice && invoice && window.isSecureContext && typeof navigator.share === 'function') {
        // Share only the public invoice text, never the authenticated operation URL.
        const data = { text: invoice.textContent.trim() };
        if (typeof navigator.canShare !== 'function' || navigator.canShare(data)) {
            shareInvoice.hidden = false;
            shareInvoice.addEventListener('click', async () => {
                const message = document.querySelector('[data-share-message]');
                shareInvoice.disabled = true;
                shareInvoice.setAttribute('aria-busy', 'true');
                message.textContent = '';
                try { await navigator.share(data); }
                catch (error) {
                    if (error.name !== 'AbortError') message.textContent = t('Sharing unavailable. Use Copy invoice instead.');
                } finally {
                    shareInvoice.disabled = false;
                    shareInvoice.removeAttribute('aria-busy');
                }
            });
        }
    }
    const status = document.querySelector('[data-status-url]');
    if (status && status.dataset.final !== 'true') {
        let running = false;
        const timer = setInterval(async () => {
            if (document.hidden || running) return;
            running = true;
            try {
                const response = await fetch(status.dataset.statusUrl, { headers: { Accept: 'application/json' }, cache: 'no-store' });
                if (!response.ok || response.redirected) throw new Error();
                const data = await response.json();
                const settled = data.state === 'Settled' && status.dataset.state !== data.state;
                status.textContent = data.stateLabel || data.state;
                status.dataset.state = data.state;
                const failure = document.querySelector('[data-payment-failure]');
                if (failure) {
                    failure.hidden = data.state !== 'Failed';
                    failure.querySelector('[data-failure-message]').textContent = data.failureMessage || '';
                }
                if (data.final || settled) { clearInterval(timer); location.reload(); }
                document.querySelector('.ln-wallet__status-error').textContent = '';
            } catch {
                document.querySelector('.ln-wallet__status-error').textContent = t('Status unavailable. Check again when connected; do not assume the payment failed.');
            } finally { running = false; }
        }, 3000);
    }
    const balance = document.querySelector('[data-balance-url]');
    const history = document.querySelector('[data-history-url]');
    if (balance || history) {
        let running = false;
        setInterval(async () => {
            if (document.hidden) return;
            const fiatRefresh = refreshFiat();
            if (running) return fiatRefresh;
            running = true;
            try {
                const response = await fetch(balance ? balance.dataset.balanceUrl : history.dataset.historyUrl,
                    { headers: { Accept: 'application/json' }, cache: 'no-store' });
                if (!response.ok || response.redirected) throw new Error();
                const data = await response.json();
                if (balance) {
                    if (typeof data.balanceSats !== 'number' || !Number.isFinite(data.balanceSats) || data.balanceSats < 0) throw new Error();
                    balance.querySelector('[data-balance-amount]').textContent = new Intl.NumberFormat('en-US', { maximumFractionDigits: 3 }).format(data.balanceSats);
                    const fiat = balance.querySelector('[data-fiat-sats]');
                    if (fiat) { fiat.dataset.fiatSats = String(data.balanceSats); renderFiat(fiat); }
                    balance.querySelector('strong').hidden = false;
                    balance.querySelector('[data-balance-error]').hidden = true;
                } else {
                    document.querySelector('[data-history-error]').textContent = '';
                    if (typeof data.snapshot !== 'string') throw new Error();
                    if (data.snapshot !== history.dataset.historySnapshot) location.reload();
                }
            } catch {
                if (balance) {
                    balance.querySelector('strong').hidden = true;
                    const fiat = balance.querySelector('[data-fiat-sats]');
                    if (fiat) { fiat.dataset.fiatSats = ''; renderFiat(fiat); }
                    const error = balance.querySelector('[data-balance-error]');
                    error.textContent = t('Balance unavailable. Reconnect or sign in again to refresh it.');
                    error.hidden = false;
                } else document.querySelector('[data-history-error]').textContent = t('History unavailable. Reconnect or sign in again to refresh it.');
            } finally { await fiatRefresh; running = false; }
        }, 30000);
    } else if (fiatNote && fiatElements.length) setInterval(refreshFiat, 30000);
})();
