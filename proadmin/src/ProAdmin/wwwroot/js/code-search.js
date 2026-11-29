// «Поиск по коду» на вкладках разделов: запрос уходит в /CodeSearch, результат вставляется фрагментом.
(function () {
    function init(box) {
        if (box.dataset.ready) return;
        box.dataset.ready = '1';

        const form = box.querySelector('.cs-controls');
        const body = box.querySelector('.cs-body');
        const open = box.querySelector('.cs-open');
        const q = form.elements.q;
        const openKey = 'codeSearch.open.' + box.dataset.searchArea;

        try {
            const wasOpen = JSON.parse(localStorage.getItem(openKey) || 'null');
            if (typeof wasOpen === 'boolean') box.open = wasOpen;
        } catch { /* нет localStorage - не запоминаем */ }

        function params() {
            const p = new URLSearchParams({ area: form.elements.area.value, q: q.value.trim() });
            if (form.elements.ref.value) p.set('ref', form.elements.ref.value);
            return p;
        }

        function syncLink() { open.href = '/CodeSearch?' + params(); }

        let seq = 0;
        async function search(fresh) {
            syncLink();
            if (!q.value.trim()) {
                body.innerHTML = '';
                return;
            }
            const p = params();
            p.set('fragment', 'true');
            if (fresh) p.set('fresh', 'true');

            const my = ++seq;
            body.classList.add('aw-loading');
            if (!body.firstElementChild) body.innerHTML = '<div class="aw-note">Ищу в GitLab…</div>';
            try {
                const r = await fetch('/CodeSearch?' + p, { credentials: 'same-origin', headers: { 'X-Requested-With': 'fetch' } });
                if (my !== seq) return;
                if (r.redirected || !r.ok) {
                    body.innerHTML = '<div class="aw-note">Не удалось выполнить поиск (' + (r.redirected ? 'нужно войти заново' : 'HTTP ' + r.status) + ').</div>';
                    return;
                }
                body.innerHTML = await r.text();
            } catch (e) {
                if (my === seq) body.innerHTML = '<div class="aw-note">Не удалось выполнить поиск: ' + e.message + '</div>';
            } finally {
                if (my === seq) body.classList.remove('aw-loading');
            }
        }

        form.addEventListener('submit', e => { e.preventDefault(); search(true); });
        form.elements.area.addEventListener('change', () => search(false));
        form.elements.ref.addEventListener('change', () => search(false));
        q.addEventListener('input', syncLink);
        box.addEventListener('toggle', () => {
            try { localStorage.setItem(openKey, JSON.stringify(box.open)); } catch { /* приватный режим */ }
        });
        // Фокус - только когда блок открывает пользователь: toggle приходит и при восстановлении открытого блока на загрузке.
        box.querySelector('summary').addEventListener('click', () => setTimeout(() => { if (box.open) q.focus(); }));
        syncLink();
    }

    function start() { document.querySelectorAll('details.cs[data-search-area]').forEach(init); }
    if (document.readyState === 'loading') document.addEventListener('DOMContentLoaded', start); else start();
})();
