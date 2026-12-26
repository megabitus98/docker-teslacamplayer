// Blazor runs this before the client starts. Up to v0.6.0 the page and its files were sent without Cache-Control,
// so after the upgrade a browser can still show the old page with the old stylesheet and scripts, for days.
// That page is recognised by its stylesheet, which has no ?v= yet, and is loaded again. Once per address: the browser
// keeps a copy of the page for each one, and a copy that comes back after that (a caching proxy) must not loop.
export function beforeStart() {
    if (!document.querySelector('link[href="css/app.css"]') || sessionStorage.getItem("upgraded") === location.href) return;

    sessionStorage.setItem("upgraded", location.href);
    location.reload();
    return new Promise(() => {}); // the new client does not work in the old page
}
