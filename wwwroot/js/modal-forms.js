// Opens links marked with data-modal in a Bootstrap modal.
//   <a data-modal>        loads a form page; a successful save reloads the page behind the pop-up.
//   <a data-modal="view"> loads a details page; its forms post in place and the pop-up refreshes.
// The server returns only the page fragment (inside [data-modal-content]) for requests sent with X-Requested-With.
(function () {
    var modalEl, dialogEl, modal, titleEl, bodyEl;
    var mode = 'form', currentUrl = null, dirty = false;
    var headers = { 'X-Requested-With': 'XMLHttpRequest' };

    function ensureModal() {
        if (modalEl) return;
        modalEl = document.createElement('div');
        modalEl.className = 'modal fade';
        modalEl.tabIndex = -1;
        modalEl.innerHTML =
            '<div class="modal-dialog modal-dialog-scrollable"><div class="modal-content">' +
            '<div class="modal-header"><h5 class="modal-title"></h5>' +
            '<button type="button" class="btn-close" data-bs-dismiss="modal" aria-label="Close"></button></div>' +
            '<div class="modal-body"></div></div></div>';
        document.body.appendChild(modalEl);
        dialogEl = modalEl.querySelector('.modal-dialog');
        titleEl = modalEl.querySelector('.modal-title');
        bodyEl = modalEl.querySelector('.modal-body');
        modal = new bootstrap.Modal(modalEl);
        modalEl.addEventListener('shown.bs.modal', function () {
            if (mode !== 'form') return;
            var first = bodyEl.querySelector('input:not([type=hidden]), select, textarea');
            if (first) first.focus();
        });
        modalEl.addEventListener('hidden.bs.modal', function () {
            bodyEl.innerHTML = '';
            // Something was changed from a details pop-up, so refresh the grid behind it.
            if (dirty) { dirty = false; window.location.reload(); }
        });
    }

    function showError(message) {
        var div = document.createElement('div');
        div.className = 'alert alert-danger mb-0';
        div.textContent = message;
        bodyEl.innerHTML = '';
        bodyEl.appendChild(div);
    }

    function render(html) {
        var doc = new DOMParser().parseFromString(html, 'text/html');
        var content = doc.querySelector('[data-modal-content]');
        if (!content) { showError('Unable to load the content.'); return; }

        var heading = content.querySelector('h3');
        titleEl.textContent = heading ? heading.textContent : '';
        if (heading) heading.remove();

        content.querySelectorAll('form').forEach(function (form) {
            Array.from(form.classList).forEach(function (c) { if (c.indexOf('col-') === 0) form.classList.remove(c); });
            form.addEventListener('submit', function (e) { e.preventDefault(); submit(form); });
        });
        content.querySelectorAll('a.btn-link').forEach(function (a) {
            a.setAttribute('href', '#');
            a.setAttribute('data-bs-dismiss', 'modal');
        });

        bodyEl.innerHTML = '';
        bodyEl.appendChild(content);
    }

    function load(url) {
        return fetch(url, { headers: headers, credentials: 'same-origin' })
            .then(function (r) {
                if (!r.ok) throw new Error(r.status);
                return r.text();
            })
            .then(render);
    }

    function submit(form) {
        form.querySelectorAll('button').forEach(function (b) { b.disabled = true; });
        fetch(form.action, {
            method: 'POST',
            body: new FormData(form),
            headers: headers,
            credentials: 'same-origin',
            redirect: 'manual'
        }).then(function (r) {
            // A redirect means the action succeeded.
            if (r.type === 'opaqueredirect') {
                if (mode === 'form') { window.location.reload(); return null; }
                dirty = true;
                return load(currentUrl);
            }
            if (!r.ok) { showError('The request failed (' + r.status + ').'); return null; }
            return r.text().then(render);
        }).catch(function () {
            showError('The request failed. Check your connection and try again.');
        });
    }

    function open(url, openMode) {
        ensureModal();
        mode = openMode;
        currentUrl = url;
        dialogEl.className = 'modal-dialog modal-dialog-scrollable ' + (mode === 'view' ? 'modal-xl' : 'modal-lg');
        titleEl.textContent = '';
        bodyEl.innerHTML = '<div class="text-center text-muted py-4">Loading...</div>';
        modal.show();
        load(url).catch(function () { showError('Unable to load the content.'); });
    }

    // Product form: picking a brand pre-fills margin and preferred supplier (works on the page and in the pop-up).
    document.addEventListener('change', function (e) {
        var sel = e.target.closest('select[data-brand-defaults]');
        if (!sel) return;
        var raw = sel.getAttribute('data-brand-defaults');
        if (!raw) return;
        var d;
        try { d = JSON.parse(raw).find(function (x) { return x.id == sel.value; }); } catch (err) { return; }
        if (!d) return;
        var type = sel.getAttribute('data-product-type');
        var m = type === 'Tire' ? d.marginTire : type === 'Wheel' ? d.marginWheel : d.marginPart;
        var form = sel.form || document;
        var margin = form.querySelector('#margin');
        if (margin && !margin.value && m != null) margin.value = m;
        var sup = form.querySelector('#supplier');
        if (sup && !sup.value && d.preferredSupplierId) sup.value = d.preferredSupplierId;
    });

    document.addEventListener('click', function (e) {
        var a = e.target.closest('a[data-modal]');
        if (!a || e.ctrlKey || e.metaKey || e.shiftKey || e.button !== 0) return;
        e.preventDefault();
        open(a.href, a.getAttribute('data-modal') === 'view' ? 'view' : 'form');
    });
})();
