for (const editor of document.querySelectorAll("[data-issue-editor]")) {
    const form = editor.closest("form");
    const text = editor.querySelector("textarea");
    const write = editor.querySelector("[data-write]");
    const preview = editor.querySelector("[data-preview]");
    const output = editor.querySelector("[data-output]");
    let pending;

    function setPreview(active) {
        text.hidden = active;
        output.hidden = !active;
        write.classList.toggle("active", !active);
        preview.classList.toggle("active", active);
        write.setAttribute("aria-pressed", String(!active));
        preview.setAttribute("aria-pressed", String(active));
    }

    editor.querySelector("[data-editor-controls]").hidden = false;
    write.addEventListener("click", () => {
        pending?.abort();
        setPreview(false);
        text.focus();
    });
    preview.addEventListener("click", async () => {
        pending?.abort();
        pending = new AbortController();
        setPreview(true);
        if (!text.value.trim()) {
            output.textContent = "Nothing to preview.";
            return;
        }
        output.textContent = "Loading preview…";
        const data = new FormData();
        data.set("__RequestVerificationToken", form.querySelector('input[name="__RequestVerificationToken"]').value);
        data.set("markdown", text.value);
        try {
            const response = await fetch(editor.dataset.previewUrl, { method: "POST", body: data, signal: pending.signal });
            if (!response.ok || response.redirected) throw new Error("Preview unavailable");
            output.innerHTML = await response.text();
            output.dispatchEvent(new Event('markdown-rendered', { bubbles: true }));
        } catch (error) {
            if (error.name !== "AbortError") output.textContent = "Preview unavailable. Your draft is saved in the Write tab.";
        }
    });
}
