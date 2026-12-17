(() => {
    const form = document.getElementById('jenkins-connection');
    const test = document.getElementById('jenkins-test');
    const spinner = test.querySelector('.spinner-border');
    const result = document.getElementById('jenkins-result');
    const warning = document.getElementById('http-warning');
    let pending;

    function clearTest() {
        pending?.abort();
        pending = null;
        test.disabled = false;
        spinner.hidden = true;
        result.hidden = true;
        warning.hidden = !/^http:/i.test(form.elements.BaseUrl.value.trim());
    }

    form.addEventListener('input', () => {
        document.getElementById('jenkins-notice')?.remove();
        clearTest();
    });
    clearTest();

    test.addEventListener('click', async () => {
        if (!form.reportValidity()) return;

        const controller = new AbortController();
        pending = controller;
        test.disabled = true;
        spinner.hidden = false;
        result.hidden = true;
        try {
            const response = await fetch(form.dataset.testUrl, {
                method: 'POST',
                body: new FormData(form),
                redirect: 'error',
                signal: controller.signal
            });
            if (!response.ok) throw new Error();
            const data = await response.json();
            if (controller.signal.aborted) return;
            result.className = data.success ? 'alert alert-success' : 'alert alert-danger';
            result.textContent = data.success ? data.value : data.error;
        } catch {
            if (controller.signal.aborted) return;
            result.className = 'alert alert-danger';
            result.textContent = 'The connection test could not complete. Reload the page and try again.';
        } finally {
            if (pending === controller) {
                pending = null;
                test.disabled = false;
                spinner.hidden = true;
                result.hidden = false;
            }
        }
    });
})();
