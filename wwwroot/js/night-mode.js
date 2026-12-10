(() => {
    const root = document.documentElement;
    const storageKey = "dashlane-theme";
    const systemTheme = matchMedia("(prefers-color-scheme: dark)");
    const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
    let preference;
    let toggle;
    let transition;

    try { preference = localStorage.getItem(storageKey); } catch { }

    function applyTheme() {
        const night = preference === "night" || (preference !== "day" && systemTheme.matches);
        root.dataset.theme = night ? "night" : "day";
        toggle?.setAttribute("aria-pressed", String(night));
    }

    applyTheme();
    systemTheme.addEventListener("change", applyTheme);
    window.addEventListener("storage", event => {
        if (event.key !== storageKey && event.key !== null) return;
        preference = event.newValue;
        applyTheme();
    });

    document.addEventListener("DOMContentLoaded", () => {
        toggle = document.querySelector("[data-night-mode-toggle]");
        if (!toggle) return;
        applyTheme();
        toggle.hidden = false;
        toggle.addEventListener("click", () => {
            if (transition) return;
            const setTheme = () => {
                preference = root.dataset.theme === "night" ? "day" : "night";
                applyTheme();
                try { localStorage.setItem(storageKey, preference); } catch { }
            };

            if (reducedMotion.matches || !document.startViewTransition) {
                setTheme();
                return;
            }

            const bounds = toggle.getBoundingClientRect();
            root.style.setProperty("--relight-x", `${bounds.left + bounds.width / 2}px`);
            root.style.setProperty("--relight-y", `${bounds.top + bounds.height / 2}px`);
            root.classList.add("theme-relighting");
            const current = document.startViewTransition(setTheme);
            transition = current;
            const finish = () => {
                if (transition !== current) return;
                root.classList.remove("theme-relighting");
                transition = null;
            };
            current.finished.then(finish, finish);
        });
    });
})();
