// Address suggestions on the finder (D192), as a combobox (D194). Once a few characters are typed
// and typing pauses, ask the API (same origin, so the content security policy's connect-src
// 'self' allows it) for the county's addresses that match, and list them under the field. The
// field keeps focus: the arrow keys move through the options (aria-activedescendant), Enter
// takes the one they're on, Escape closes the list, and a click takes one too. Nothing is kept:
// no cookie or referrer goes with the question, and the answer is labels only. Without
// JavaScript, or when the geocoder can't answer, the field is a plain text field and the search
// says which place it means (D187).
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
        // A combobox only once there is something to open: without this script the field is plain.
        input.setAttribute('role', 'combobox');
        input.setAttribute('aria-autocomplete', 'list');
        input.setAttribute('aria-controls', list.id);
        input.setAttribute('aria-expanded', 'false');

        const min = Number(input.dataset.suggestMin) || 6;
        let timer = 0;
        let asking = null;
        let labels = [];
        let active = -1;

        const options = () => Array.from(list.querySelectorAll('[role="option"]'));

        const mark = () => {
            options().forEach((option, i) => option.setAttribute('aria-selected', i === active ? 'true' : 'false'));
            if (active >= 0 && !list.hidden) {
                input.setAttribute('aria-activedescendant', input.id + '-option-' + active);
                options()[active].scrollIntoView({ block: 'nearest' });
            } else {
                input.removeAttribute('aria-activedescendant');
            }
        };

        const open = (yes) => {
            list.hidden = !yes;
            input.setAttribute('aria-expanded', yes ? 'true' : 'false');
            if (!yes) {
                active = -1;
            }

            mark();
        };

        const take = (label) => {
            input.value = label;
            // A place chosen for the old address (D187) isn't one for this.
            input.form?.querySelector('input[name="addressChoice"]')?.remove();
            clear();
            input.focus();
        };

        const clear = () => {
            labels = [];
            list.replaceChildren();
            open(false);
            status.textContent = '';
        };

        const show = (found) => {
            labels = found;
            active = -1;
            list.replaceChildren(...found.map((label, i) => {
                const option = document.createElement('li');
                option.id = input.id + '-option-' + i;
                option.setAttribute('role', 'option');
                option.setAttribute('aria-selected', 'false');
                option.textContent = label;
                // Keep focus in the field, so the list isn't closed under the pointer.
                option.addEventListener('mousedown', (e) => e.preventDefault());
                option.addEventListener('click', () => take(label));
                return option;
            }));
            open(found.length > 0);
            status.textContent = found.length === 0 ? '' : (status.dataset.countText || '').replace('{count}', String(found.length));
        };

        // The arrows open a closed list on its first or last option, then move, wrapping round.
        const move = (step) => {
            if (labels.length === 0) {
                return false;
            }

            if (list.hidden || active < 0) {
                active = step > 0 ? 0 : labels.length - 1;
                open(true);
                return true;
            }

            active = (active + step + labels.length) % labels.length;
            mark();
            return true;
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
                if (input.value.trim() === typed && document.activeElement === input) {
                    show(Array.isArray(body.suggestions) ? body.suggestions.filter((s) => typeof s === 'string') : []);
                }
            } catch {
                // Asked again, or offline: nothing to suggest.
            }
        };

        input.addEventListener('input', () => {
            clearTimeout(timer);
            active = -1;
            mark();
            timer = setTimeout(ask, pause);
        });
        input.addEventListener('keydown', (e) => {
            if (e.altKey || e.ctrlKey || e.metaKey) {
                return;
            }

            if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
                if (move(e.key === 'ArrowDown' ? 1 : -1)) {
                    e.preventDefault();
                }
            } else if (e.key === 'Enter' && !list.hidden && active >= 0) {
                // Takes the option instead of sending the form.
                e.preventDefault();
                take(labels[active]);
            } else if (e.key === 'Escape' && !list.hidden) {
                e.preventDefault();
                asking?.abort();
                clearTimeout(timer);
                open(false);
            }
        });
        input.addEventListener('blur', () => open(false));
    };

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', wire);
    } else {
        wire();
    }

    window.Blazor?.addEventListener('enhancedload', wire);
})();
