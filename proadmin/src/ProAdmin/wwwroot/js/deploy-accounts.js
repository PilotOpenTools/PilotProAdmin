document.querySelectorAll('#deploy-accounts [data-check-deploy]').forEach(check => {
    const card = check.closest('[data-contour]');
    const form = check.form;
    const contour = card.dataset.contour;
    const address = form.querySelector(`[data-pilot-url="${contour}"]`);
    const license = form.elements.namedItem('Form.ReportsLicenseType');
    const login = card.querySelector('input[name$=".Login"]');
    const password = card.querySelector('input[name$=".Password"]');
    const passwordState = card.querySelector('[data-password-state]');
    const show = card.querySelector('[data-show-password]');
    const result = card.querySelector('[data-deploy-result]');
    const initialPasswordState = passwordState.textContent;
    const initialLogin = login.value;
    let request;

    function setResult(message, level) {
        result.className = level ? `alert alert-${level}` : 'alert';
        result.textContent = message;
        result.hidden = !message;
    }

    function setPasswordVisible(visible) {
        password.type = visible ? 'text' : 'password';
        show.textContent = visible ? 'Скрыть пароль' : 'Показать пароль';
    }

    function updatePasswordState() {
        show.disabled = !password.value;
        if (!password.value) setPasswordVisible(false);
        if (password.value) passwordState.textContent = 'Введён новый пароль';
        else if (login.value.trim() !== initialLogin) passwordState.textContent = 'Введите пароль для этого логина';
        else passwordState.textContent = initialPasswordState;
    }

    function clearResult() {
        request?.abort();
        request = undefined;
        check.disabled = false;
        setResult('');
    }

    license.addEventListener('input', clearResult);
    for (const field of [address, login, password]) {
        field.addEventListener('input', () => {
            clearResult();
            updatePasswordState();
        });
    }
    show.addEventListener('click', () => setPasswordVisible(password.type === 'password'));
    check.addEventListener('click', async () => {
        const controller = new AbortController();
        request = controller;
        check.disabled = true;
        setResult('Проверяем связь с Pilot…');
        const body = new URLSearchParams({
            __RequestVerificationToken: form.elements.namedItem('__RequestVerificationToken').value,
            contour,
            pilotUrl: address.value,
            login: login.value,
            password: password.value,
            licenseType: license.value
        });
        let timedOut = false;
        const timeout = setTimeout(() => {
            timedOut = true;
            controller.abort();
        }, 30_000);

        try {
            const response = await fetch(check.dataset.checkDeploy, {
                method: 'POST', body, signal: controller.signal
            });
            if (response.status === 403) {
                if (request === controller) setResult('Для проверки нужны права администратора ProAdmin.', 'error');
                return;
            }
            if (!response.ok || response.redirected) throw new Error('Проверка недоступна');
            const { message, level } = await response.json();
            if (request === controller) setResult(message, level);
        } catch {
            if (request === controller) {
                setResult(timedOut ? 'Проверка не завершилась за 30 секунд. Повторите попытку.'
                    : 'Не удалось получить результат. Повторите проверку.', 'error');
            }
        } finally {
            clearTimeout(timeout);
            if (request === controller) {
                request = undefined;
                check.disabled = false;
            }
        }
    });

    updatePasswordState();
    show.hidden = false;
    check.hidden = false;
});
