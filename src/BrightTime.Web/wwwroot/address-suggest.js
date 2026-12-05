// Address suggestions on the finder (D192). Once a few characters are typed and typing pauses,
// ask the API (same origin, so the content security policy's connect-src 'self' allows it) for
// the county's addresses that match, and list them under the field as buttons; choosing one puts
// it in the field. Nothing is kept: no cookie or referrer goes with the question, and the answer
// is labels only. Without JavaScript, or when the geocoder can't answer, the field works as
// before and the search says which place it means (D187).
(() => {
    const pause = 400;

    const wire = () => {
        const input = document.querySelector('input[data-suggest]');
        if (!input || input.dataset.suggestWired) {
            return;
        }

        const list = document.getElementById(input.id + '-suggestions');
        const status = document.getElementById(input.id + '-suggested');
        if (!list || !status) {
            return;
        }

        input.dataset.suggestWired = 'yes';
        const min = Number(input.dataset.suggestMin) || 6;
        let timer = 0;
        let asking = null;

        const clear = () => {
            list.replaceChildren();
            list.hidden = true;
            status.textContent = '';
        };

        const show = (labels) => {
            list.replaceChildren(...labels.map((label) => {
                const button = document.createElement('button');
                button.type = 'button';
                button.className = 'secondary-button';
                button.textContent = label;
                button.addEventListener('click', () => {
                    input.value = label;
                    // A place chosen for the old address (D187) isn't one for this.
                    input.form?.querySelector('input[name="addressChoice"]')?.remove();
                    clear();
                    input.focus();
                });
                const item = document.createElement('li');
                item.append(button);
                return item;
            }));
            list.hidden = labels.length === 0;
            status.textContent = labels.length === 0 ? '' : (status.dataset.countText || '').replace('{count}', String(labels.length));
        };

        const ask = async () => {
            const typed = input.value.trim();
            asking?.abort();
            if (typed.length < min) {
                clear();
                return;
            }

            asking = new AbortController();
            try {
                const answer = await fetch(input.dataset.suggest + '?q=' + encodeURIComponent(typed), {
                    signal: asking.signal,
                    credentials: 'omit',
                    referrerPolicy: 'no-referrer',
                    headers: { Accept: 'application/json' },
                });
                if (!answer.ok) {
                    clear();
                    return;
                }

                const body = await answer.json();
                if (input.value.trim() === typed) {
                    show(Array.isArray(body.suggestions) ? body.suggestions.filter((s) => typeof s === 'string') : []);
                }
            } catch {
                // Asked again, or offline: nothing to suggest.
            }
        };

        input.addEventListener('input', () => {
            clearTimeout(timer);
            timer = setTimeout(ask, pause);
        });
        input.addEventListener('keydown', (e) => {
            if (e.key === 'Escape' && !list.hidden) {
                clear();
            }
        });
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', wire);
    } else {
        wire();
    }

    window.Blazor?.addEventListener('enhancedload', wire);
})();
