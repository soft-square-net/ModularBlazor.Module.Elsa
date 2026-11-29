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
})();
