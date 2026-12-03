(function () {
    var shell = document.querySelector(".auth-shell");
    if (!shell || matchMedia("(prefers-reduced-motion: reduce)").matches) return;
    addEventListener("pointermove", function (e) {
        shell.style.setProperty("--mx", (e.clientX / innerWidth - 0.5).toFixed(3));
        shell.style.setProperty("--my", (e.clientY / innerHeight - 0.5).toFixed(3));
    });
})();