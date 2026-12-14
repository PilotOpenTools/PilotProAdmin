// База знаний (/Rag): загрузка файлов и папок, обновление таблицы во время индексации, фильтр по имени, копирование адреса и ключа.
(() => {
    const MAX_PARALLEL = 3;
    const LIVE_DELAY_MS = 2500;
    const FAST_POLLS = 3;

    // ---------------------------------------------------------------- копирование и показ ключа
    document.addEventListener('click', async e => {
        const target = e.target instanceof Element ? e.target : null;
        const copy = target?.closest('[data-copy-from]');
        if (copy) {
            const source = document.getElementById(copy.dataset.copyFrom);
            const text = source instanceof HTMLInputElement ? source.value : source?.textContent ?? '';
            try {
                await navigator.clipboard.writeText(text);
            } catch {
                // Без HTTPS clipboard недоступен: выделяем текст, чтобы скопировать вручную.
                const field = source instanceof HTMLInputElement ? source : null;
                if (field) { const type = field.type; field.type = 'text'; field.select(); document.execCommand('copy'); field.type = type; }
            }
            const old = copy.textContent;
            copy.textContent = 'Скопировано';
            setTimeout(() => { copy.textContent = old; }, 1500);
        }
        const reveal = target?.closest('[data-reveal]');
        if (reveal) {
            const field = document.getElementById(reveal.dataset.reveal);
            if (field instanceof HTMLInputElement) {
                const show = field.type === 'password';
                field.type = show ? 'text' : 'password';
                reveal.textContent = show ? 'Скрыть' : 'Показать';
                reveal.setAttribute('aria-pressed', String(show));
            }
        }
    });

    // ---------------------------------------------------------------- обновление состояния
    let timer = 0;
    let polls = 0;
    let busyUploads = 0;

    // Фильтр по имени файла (как в каталоге модулей): после подмены таблицы применяется заново.
    const filter = document.getElementById('filter');
    function applyFilter() {
        if (!filter) return;
        const q = filter.value.trim().toLowerCase();
        document.querySelectorAll('#rag-files tbody.folder').forEach(body => {
            let visible = 0;
            body.querySelectorAll('tr[data-name]').forEach(tr => {
                tr.hidden = q.length > 0 && !tr.dataset.name.includes(q);
                if (!tr.hidden) visible++;
            });
            body.hidden = visible === 0;
        });
    }
    filter?.addEventListener('input', applyFilter);

    async function refresh() {
        const response = await fetch('/Rag?handler=Live', { headers: { 'X-Requested-With': 'fetch' }, credentials: 'same-origin' });
        if (!response.ok) return null;
        const doc = new DOMParser().parseFromString(await response.text(), 'text/html');
        for (const id of ['rag-summary', 'rag-legend', 'rag-files']) {
            const fresh = doc.getElementById(id);
            const old = document.getElementById(id);
            if (fresh && old) old.replaceWith(fresh);
        }
        applyFilter();
        return document.getElementById('rag-summary')?.dataset.busy === 'true';
    }

    function schedule(fast) {
        clearTimeout(timer);
        polls = fast ? FAST_POLLS : polls;
        timer = setTimeout(async () => {
            let busy = false;
            try { busy = await refresh(); } catch { /* сеть моргнула: попробуем ещё раз */ busy = true; }
            // Пока идёт индексация или загрузка - обновляем; после неё ещё несколько раз, пока состояние не устоится.
            if (busy || busyUploads > 0) { polls = FAST_POLLS; schedule(false); }
            else if (polls-- > 0) schedule(false);
        }, LIVE_DELAY_MS);
    }

    if (document.getElementById('rag-summary')?.dataset.busy === 'true') schedule(true);

    // ---------------------------------------------------------------- загрузка
    const drop = document.getElementById('rag-drop');
    const list = document.getElementById('rag-uploads');
    const form = document.getElementById('rag-upload-form');
    if (!drop || !list || !form) return; // загрузка только у администратора

    const uploadUrl = form.getAttribute('action') || '/Rag?handler=Upload';
    const token = form.querySelector('input[name="__RequestVerificationToken"]')?.value ?? '';
    const maxBytes = Number(drop.dataset.maxMb || 0) * 1024 * 1024;
    const queue = [];
    let active = 0;

    const fmt = n => n < 1048576 ? `${Math.max(1, Math.round(n / 1024))} КБ` : `${(n / 1048576).toFixed(n < 10485760 ? 1 : 0)} МБ`;

    function addRow(entry) {
        const li = document.createElement('li');
        li.className = 'rag-upload';
        const name = document.createElement('span');
        name.className = 'rag-upload-name';
        name.textContent = entry.path;
        const meter = document.createElement('progress');
        meter.max = 100;
        meter.value = 0;
        meter.setAttribute('aria-label', `Загрузка: ${entry.path}`);
        const state = document.createElement('span');
        state.className = 'muted small';
        state.textContent = `в очереди · ${fmt(entry.file.size)}`;
        li.append(name, meter, state);
        list.append(li);
        entry.row = { li, meter, state };
    }

    function finish(entry, ok, text) {
        entry.row.meter.hidden = true;
        entry.row.state.textContent = text;
        entry.row.li.classList.add(ok ? 'is-ok' : 'is-fail');
        active--;
        busyUploads--;
        pump();
    }

    function send(entry) {
        const xhr = new XMLHttpRequest();
        xhr.open('POST', uploadUrl);
        xhr.setRequestHeader('RequestVerificationToken', token);
        xhr.setRequestHeader('X-File-Name', encodeURIComponent(entry.path));
        xhr.setRequestHeader('Content-Type', 'application/octet-stream');
        xhr.upload.onprogress = e => {
            if (!e.lengthComputable) return;
            entry.row.meter.value = Math.round(e.loaded / e.total * 100);
            entry.row.state.textContent = e.loaded >= e.total ? 'EzRag принимает файл…' : `${fmt(e.loaded)} из ${fmt(e.total)}`;
        };
        xhr.onload = () => {
            let answer = null;
            try { answer = JSON.parse(xhr.responseText); } catch { /* не JSON: ответ прокси или страница ошибки */ }
            if (xhr.status === 200 && answer?.ok) finish(entry, true, answer.replaced ? 'заменён' : 'загружен');
            else if (xhr.status === 403) finish(entry, false, 'нет прав: загружать файлы может администратор админки');
            else finish(entry, false, answer?.error ?? `ошибка ${xhr.status}`);
        };
        xhr.onerror = () => finish(entry, false, 'связь прервана');
        xhr.send(entry.file);
    }

    function pump() {
        while (active < MAX_PARALLEL && queue.length > 0) {
            active++;
            send(queue.shift());
        }
        if (active === 0 && queue.length === 0) schedule(true);
    }

    function enqueue(items) {
        for (const item of items) {
            const entry = { file: item.file, path: item.path };
            addRow(entry);
            if (maxBytes > 0 && entry.file.size > maxBytes) {
                entry.row.meter.hidden = true;
                entry.row.state.textContent = `больше ${fmt(maxBytes)}: EzRag такой файл не примет`;
                entry.row.li.classList.add('is-fail');
                continue;
            }
            busyUploads++;
            queue.push(entry);
        }
        pump();
    }

    // Папки из перетаскивания: обходим записи файловой системы браузера.
    async function walk(entry, prefix, out) {
        if (entry.isFile) {
            const file = await new Promise((resolve, reject) => entry.file(resolve, reject));
            out.push({ file, path: prefix + entry.name });
        } else if (entry.isDirectory) {
            const reader = entry.createReader();
            for (;;) {
                const batch = await new Promise((resolve, reject) => reader.readEntries(resolve, reject));
                if (batch.length === 0) break;
                for (const child of batch) await walk(child, `${prefix}${entry.name}/`, out);
            }
        }
    }

    async function fromDrop(dataTransfer) {
        const out = [];
        const entries = [...dataTransfer.items].map(item => item.webkitGetAsEntry?.()).filter(Boolean);
        if (entries.length > 0) {
            for (const entry of entries) await walk(entry, '', out);
        } else {
            for (const file of dataTransfer.files) out.push({ file, path: file.name });
        }
        return out;
    }

    // Перетаскивать можно на любое место страницы; рамка показывает область базы знаний.
    const hasFiles = e => [...(e.dataTransfer?.types ?? [])].includes('Files');
    document.addEventListener('dragover', e => { if (hasFiles(e)) { e.preventDefault(); drop.classList.add('is-over'); } });
    document.addEventListener('dragleave', e => { if (!e.relatedTarget) drop.classList.remove('is-over'); });
    document.addEventListener('drop', async e => {
        if (!hasFiles(e)) return;
        e.preventDefault();
        drop.classList.remove('is-over');
        enqueue(await fromDrop(e.dataTransfer));
    });
    document.getElementById('rag-pick-files')?.addEventListener('change', e => {
        enqueue([...e.target.files].map(file => ({ file, path: file.name })));
        e.target.value = '';
    });
    document.getElementById('rag-pick-folder')?.addEventListener('change', e => {
        enqueue([...e.target.files].map(file => ({ file, path: file.webkitRelativePath || file.name })));
        e.target.value = '';
    });
})();
