// The tab's tenant. It comes in the address (?tenant=acme) and is kept for the sign-in redirect, which loses it.
// A token is for one tenant: when the tenant asked for changes, the stored sign-in is dropped, so that a token of one
// tenant is never used in another's tab.
(function () {
    var key = 'elsa-studio.tenant';
    var asked = new URLSearchParams(window.location.search).get('tenant');
    if (asked && !/^[a-z0-9-]{1,40}$/.test(asked)) asked = null;
    if (asked && asked !== sessionStorage.getItem(key)) {
        Object.keys(sessionStorage)
            .filter(function (k) { return k.indexOf('oidc.') === 0; })
            .forEach(function (k) { sessionStorage.removeItem(k); });
        sessionStorage.setItem(key, asked);
    }
    window.elsaStudioTenant = function () { return sessionStorage.getItem(key); };

    // Studio has no page at its own root (it says there is nothing at the address): open the workflow definitions.
    var root = new URL(document.baseURI).pathname;
    if (window.location.pathname === root || window.location.pathname + '/' === root) {
        window.location.replace('workflows/definitions' + window.location.search);
    }

    // ?viewer=1: the frame shows one run and signs in as the read-only client, which the module refuses every write.
    // Kept in this window only: the editor's tab shares the session storage and must not become a viewer.
    var viewer = new URLSearchParams(window.location.search).get('viewer') === '1';
    window.elsaStudioViewer = function () { return viewer; };
    if (viewer) {
        // Only the run: without Studio's own bar and menu. Looks only; what a viewer may do is decided by the API.
        var style = document.createElement('style');
        style.textContent = '.mud-appbar, .mud-drawer { display: none !important; }' +
            ' .mud-main-content { padding: 0 !important; margin: 0 !important; }';
        document.head.appendChild(style);
    }
})();
