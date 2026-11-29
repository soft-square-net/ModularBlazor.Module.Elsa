// The platform's language. It comes in the frame address (?culture=ar, next to ?tenant=), or, when Studio is served from
// the same origin as the platform's client, from the client's saved choice. The address's value is kept for the sign-in
// redirect, which loses it. When the platform says nothing, the culture Studio saved decides, as without this file.
// Runs before the app starts, so the page is laid out in the right direction from the first paint.
(function () {
    var key = 'elsa-studio.culture';
    // The languages Studio offers. Arabic is "ar", as in the platform's client: Gregorian dates ("ar-SA" is Hijri).
    function offered(culture) {
        var language = /^(ar|en)(-[a-z0-9]{2,8})*$/i.exec(culture || '');
        return language ? (language[1].toLowerCase() === 'ar' ? 'ar' : 'en-US') : null;
    }
    function stored(storage, name) {
        try { return window[storage].getItem(name); } catch (e) { return null; }
    }
    function store(storage, name, value) {
        try { window[storage].setItem(name, value); } catch (e) { /* storage blocked */ }
    }

    var asked = offered(new URLSearchParams(window.location.search).get('culture'));
    if (asked) store('sessionStorage', key, asked);
    var platform = asked || offered(stored('localStorage', 'mb.culture')) || offered(stored('sessionStorage', key));
    window.elsaStudioCulture = function () { return platform; };

    // Studio keeps its own saved culture here. Arabic saved as another Arabic culture becomes "ar".
    var picked = stored('localStorage', 'BlazorCulture');
    if (offered(picked) === 'ar' && picked !== 'ar') store('localStorage', 'BlazorCulture', 'ar');

    var arabic = (platform || offered(picked)) === 'ar';
    var page = document.documentElement;
    page.lang = arabic ? 'ar' : 'en';
    page.dir = arabic ? 'rtl' : 'ltr';

    // The texts shown before, or without, the app.
    if (arabic) document.addEventListener('DOMContentLoaded', function () {
        function say(selector, text) {
            var element = document.querySelector(selector);
            if (element) element.textContent = text;
        }
        say('#studio-loading', 'جارٍ تحميل Elsa Studio…');
        say('#studio-error-text', 'حدث خطأ غير متوقع.');
        say('#blazor-error-ui .reload', 'إعادة التحميل');
    });
})();
