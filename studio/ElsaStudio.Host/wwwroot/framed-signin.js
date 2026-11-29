// Studio runs in a frame (the Studio's document tab). .NET's sign-in script skips its first silent sign-in in any frame,
// so Studio would see no user although the identity service knows the browser. Run that same silent sign-in here: same
// client, same scopes, no prompt. The hidden frame that receives its answer is on authentication/ and is left alone.
(function () {
    var service = window.AuthenticationService;
    if (!service || window.parent === window) return;
    var getUser = service.getUser;
    service.getUser = async function () {
        if (location.pathname.indexOf('/authentication/') < 0) await service.instance.trySilentSignIn();
        return getUser.apply(service, arguments);
    };
})();
