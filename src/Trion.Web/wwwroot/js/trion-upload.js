// Large uploads for the SDK's ZipUpload component: the file goes to /api/uploads in pieces of 16 MB, in order,
// each retried a few times, so a WoW client of 15 GB and more arrives without holding the Blazor circuit.
// Progress, the end and errors go back to the component (its .NET object).
window.trionUpload = (() => {
    const piece = 16 * 1024 * 1024;
    const headers = { 'X-Trion-Upload': '1' };
    const url = (path) => new URL(path, document.baseURI).toString();

    async function failure(r) {
        const text = await r.text();
        return new Error(text || `${r.status} ${r.statusText}`);
    }

    async function send(file, ref) {
        let r = await fetch(url('api/uploads'), {
            method: 'POST',
            headers: { ...headers, 'Content-Type': 'application/json' },
            body: JSON.stringify({ name: file.name, size: file.size }),
        });
        if (!r.ok) throw await failure(r);
        const { id } = await r.json();

        let offset = 0, shown = 0;
        while (offset < file.size) {
            for (let tries = 1; ; tries++) {
                try {
                    r = await fetch(url(`api/uploads/${id}?offset=${offset}`), {
                        method: 'PUT', headers, body: file.slice(offset, Math.min(offset + piece, file.size)),
                    });
                    if (r.ok || r.status === 409) { offset = (await r.json()).received; break; }
                    throw await failure(r);
                } catch (e) {
                    if (tries >= 5) throw e;
                    await new Promise((done) => setTimeout(done, 2000 * tries));
                }
            }
            if (Date.now() - shown > 500 || offset >= file.size) {
                shown = Date.now();
                await ref.invokeMethodAsync('Progress', offset);
            }
        }
        return id;
    }

    return {
        // The component's hidden <input type="file"> (opened by its button, a <label> for it, so the browser shows
        // the picker on the user's own click): sends what is picked
        attach(input, ref) {
            input.onchange = async () => {
                const file = input.files && input.files[0];
                if (!file) return;
                try {
                    await ref.invokeMethodAsync('Started', file.name, file.size);
                    const id = await send(file, ref);
                    await ref.invokeMethodAsync('Done', id);
                } catch (e) {
                    await ref.invokeMethodAsync('Failed', String((e && e.message) || e));
                } finally {
                    input.value = '';
                }
            };
        },
    };
})();
