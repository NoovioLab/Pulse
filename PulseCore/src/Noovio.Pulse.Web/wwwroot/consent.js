// Bandeau de consentement des sites PulseMetrics (voir VisitorConsent.cs). Le choix est un cookie posé sur le domaine
// commun, valable six mois : passé ce délai, le bandeau revient. Les scripts tiers rendus en attente
// (<script type="text/plain" data-consent-src>) ne sont chargés qu'après un accord.
(() => {
    const name = "pulse.consent";
    const maxAge = 60 * 60 * 24 * 182;

    const read = () => {
        const match = document.cookie.match(/(?:^|;\s*)pulse\.consent=([^;]*)/);
        return match ? decodeURIComponent(match[1]) : null;
    };
    const banner = () => document.getElementById("pulse-consent");

    function loadDeferredScripts() {
        document.querySelectorAll('script[type="text/plain"][data-consent-src]').forEach(placeholder => {
            const script = document.createElement("script");
            script.src = placeholder.dataset.consentSrc;
            script.async = true;
            placeholder.replaceWith(script);
        });
    }

    function save(choice) {
        const previous = read();
        const el = banner();
        let cookie = `${name}=${choice}; Max-Age=${maxAge}; Path=/; SameSite=Lax`;
        if (el && el.dataset.domain) {
            cookie += `; Domain=${el.dataset.domain}`;
        }
        if (location.protocol === "https:") {
            cookie += "; Secure";
        }
        document.cookie = cookie;
        if (el) {
            el.hidden = true;
        }

        if (choice === "accepted") {
            loadDeferredScripts();
        } else if (previous === "accepted") {
            // Retrait de l'accord : un script tiers déjà chargé ne se décharge pas, la page repart sans lui.
            location.reload();
        }
    }

    window.pulseConsent = {
        agreed: () => read() === "accepted",
        open() {
            const el = banner();
            if (el) {
                el.hidden = false;
                el.querySelector("[data-consent]")?.focus();
            }
        }
    };

    document.addEventListener("click", event => {
        const choice = event.target.closest("[data-consent]");
        if (choice) {
            save(choice.dataset.consent);
        } else if (event.target.closest("[data-consent-open]")) {
            window.pulseConsent.open();
        }
    });
})();
