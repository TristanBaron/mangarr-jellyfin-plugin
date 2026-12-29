/* Page Mangas, menu, accueil et recherche du plugin Mangarr pour Jellyfin. */
(() => {
    'use strict';

    if (window.__mangarrClient) return;
    window.__mangarrClient = true;

    const STATUS = {
        pending: 'En attente',
        approved: 'Acceptée',
        available: 'Disponible',
        declined: 'Refusée'
    };
    const PUBLICATION = { ongoing: 'En cours', completed: 'Terminé', hiatus: 'En pause', cancelled: 'Abandonné' };
    const HISTORY_KEY = 'mangarrPage';
    const SIGN_IN_KEY = 'mangarrSignIn';
    const SIGN_IN_DELAY = 10 * 60 * 1000; // durée de validité d'une demande dans Mangarr

    let page = null;
    let access = { key: null, time: 0, allowed: false, home: {}, homeSections: false };
    let searchRun = 0;
    let lastFocus = null;

    // --- Outils -----------------------------------------------------------

    /** Crée un élément. Le texte passe toujours par textContent : aucune donnée externe n'est interprétée en HTML. */
    function el(tag, props = {}, ...children) {
        const node = document.createElement(tag);
        for (const [name, value] of Object.entries(props)) {
            if (value === undefined || value === null || value === false) continue;
            if (name === 'class') node.className = value;
            else if (name.startsWith('on')) node.addEventListener(name.slice(2), value);
            else node.setAttribute(name, value === true ? '' : value);
        }
        node.append(...children.filter(c => c !== null && c !== undefined && c !== false));
        return node;
    }

    const icon = name => el('span', { class: `material-icons ${name}`, 'aria-hidden': 'true' });

    async function api(path, options = {}) {
        const client = window.ApiClient;
        const headers = { Authorization: `MediaBrowser Token="${client.accessToken()}"`, Accept: 'application/json' };
        if (options.body) headers['Content-Type'] = 'application/json';
        let response;
        try {
            response = await fetch(client.getUrl(`Mangarr/${path}`), {
                method: options.method || 'GET',
                headers,
                body: options.body ? JSON.stringify(options.body) : undefined
            });
        } catch {
            throw new Error('Jellyfin ne répond pas. Vérifie ta connexion.');
        }
        if (!response.ok) {
            const problem = await response.json().catch(() => null);
            const error = new Error(problem?.message || `Une erreur est survenue (${response.status}).`);
            error.code = problem?.code;
            throw error;
        }
        return response.status === 204 ? null : response.json();
    }

    /** Certains fournisseurs mettent du HTML dans leurs descriptions : on n'en garde que le texte. */
    function plainText(value) {
        const html = (value || '').replace(/<br\s*\/?>/gi, '\n');
        return new DOMParser().parseFromString(html, 'text/html').body.textContent.trim();
    }

    // --- Éléments d'affichage ---------------------------------------------

    /** Les couvertures de Discover passent par Jellyfin et demandent d'être connecté : elles se chargent à l'approche de l'écran. */
    const protectedCovers = new IntersectionObserver(entries => {
        for (const entry of entries) {
            if (!entry.isIntersecting) continue;
            protectedCovers.unobserve(entry.target);
            loadCover(entry.target);
        }
    }, { rootMargin: '400px' });

    async function loadCover(image) {
        const client = window.ApiClient;
        try {
            const response = await fetch(client.getUrl(image.dataset.cover), { headers: { Authorization: `MediaBrowser Token="${client.accessToken()}"` } });
            if (!response.ok) throw new Error(response.status);
            const url = URL.createObjectURL(await response.blob());
            image.addEventListener('load', () => URL.revokeObjectURL(url), { once: true });
            image.src = url;
        } catch {
            image.remove();
        }
    }

    function coverImage(manga) {
        if (manga.cover) {
            const image = el('img', { alt: '', 'data-cover': manga.cover });
            protectedCovers.observe(image);
            return image;
        }
        if (!manga.coverUrl) return null;
        const image = el('img', { src: manga.coverUrl, alt: '', loading: 'lazy', referrerpolicy: 'no-referrer' });
        image.addEventListener('error', () => image.remove());
        return image;
    }

    function cover(manga) {
        const box = el('div', { class: 'mgr-cover' }, icon('menu_book'));
        const image = coverImage(manga);
        if (image) box.append(image);
        return box;
    }

    function badge(manga) {
        if (manga.inLibrary) return el('span', { class: 'mgr-badge mgr-available' }, 'Dans la bibliothèque');
        if (!manga.requestStatus) return null;
        return el('span', { class: `mgr-badge mgr-${manga.requestStatus}` },
            manga.requestedByMe ? (STATUS[manga.requestStatus] || 'Demandé') : 'Déjà demandé');
    }

    function message(text, isError) {
        return el('p', { class: `mgr-message${isError ? ' mgr-error' : ''}`, role: isError ? 'alert' : 'status' }, text);
    }

    /** Demande un second clic avant d'agir. Sans lui, le bouton redevient normal, et la page peut de nouveau se mettre à jour. */
    function askTwice(button, question, run) {
        const label = button.textContent;
        let timer = 0;
        const reset = () => {
            clearTimeout(timer);
            delete button.dataset.confirm;
            button.textContent = label;
        };
        button.addEventListener('blur', () => { if (!button.disabled) reset(); });
        button.addEventListener('click', async () => {
            if (button.dataset.confirm !== 'yes') {
                button.dataset.confirm = 'yes';
                button.textContent = question;
                timer = setTimeout(reset, 8000);
                return;
            }
            clearTimeout(timer);
            button.disabled = true;
            try {
                await run();
            } catch (error) {
                button.closest('li').after(message(error.message, true));
                button.disabled = false;
                reset();
            }
        });
    }

    // --- Recherche --------------------------------------------------------

    const cardDetails = manga => manga.detail !== undefined ? manga.detail : [manga.year || null, manga.format].filter(Boolean).join(' · ');

    function resultCard(manga) {
        const card = el('button', { type: 'button', class: 'mgr-card', onclick: () => openDetails(manga, card) },
            cover(manga),
            el('span', { class: 'mgr-title' }, manga.title),
            el('span', { class: 'mgr-meta' }, cardDetails(manga)));
        const state = badge(manga);
        if (state) card.firstChild.append(state);
        return card;
    }

    const grid = results => el('div', { class: 'mgr-grid' }, ...results.map(manga => resultCard(manga)));

    /** Affiche les résultats dans `output`, sauf si `isCurrent` indique qu'une autre recherche les a remplacés. */
    async function showResults(query, output, list, isCurrent) {
        output.replaceChildren(message('Recherche en cours…'));
        try {
            const found = await api(`Search?q=${encodeURIComponent(query)}`);
            if (!isCurrent()) return;
            const parts = [];
            if (found.failedProviders.length) {
                parts.push(message(`Sans réponse : ${found.failedProviders.join(', ')}. Les résultats peuvent être incomplets.`));
            }
            if (!found.providers.length) {
                parts.push(message('Aucun fournisseur de métadonnées n\'est actif dans Mangarr.', true));
            } else if (found.results.length) {
                parts.push(list(found.results));
            } else {
                parts.push(message('Aucun manga trouvé. Essaie le titre anglais ou japonais.'));
            }
            output.replaceChildren(...parts);
        } catch (error) {
            if (isCurrent()) output.replaceChildren(message(error.message, true));
        }
    }

    function search(query) {
        const run = ++searchRun;
        const output = page.querySelector('.mgr-results');
        if (query.length < 2) {
            output.replaceChildren(message('Écris au moins deux lettres.'));
            return;
        }
        showResults(query, output, grid, () => run === searchRun && page);
    }

    // --- Recherche de Jellyfin --------------------------------------------

    /** Boutons de KefinTweaks qui affichent les mangas. Sans ces boutons, la section est toujours visible. */
    const MANGA_FILTERS = ['smart-search-all', 'smart-search-books', 'smart-search-request'];
    const native = { query: null, section: null, timer: 0 };

    function resetNative() {
        clearTimeout(native.timer);
        native.section?.remove();
        native.query = native.section = null;
    }

    /** Même structure que les affiches de Jellyfin et de Seerr : le thème s'applique donc de la même façon. */
    function nativeCard(manga) {
        const open = () => (manga.local === false ? openPopular(manga, card) : openDetails(manga, card, nativeCard));
        const image = el('div', { class: 'cardImageContainer coveredImage cardContent focusable mgr-poster', tabindex: 0, role: 'button', 'aria-label': manga.title, onclick: open },
            el('span', { class: 'cardImageIcon material-icons menu_book', 'aria-hidden': 'true' }),
            coverImage(manga),
            manga.local ? null : badge(manga));
        image.addEventListener('keydown', event => {
            if (event.key !== 'Enter' && event.key !== ' ') return;
            event.preventDefault();
            open();
        });
        const title = document.createElement('a', 'emby-linkbutton');
        title.classList.add('mgr-native-link');
        title.tabIndex = -1; // l'affiche est déjà accessible au clavier
        title.append(el('bdi', {}, manga.title));
        const card = el('div', { class: 'card overflowPortraitCard card-hoverable mgr-native-card' },
            el('div', { class: 'cardBox cardBox-bottompadded' },
                el('div', { class: 'cardScalable' },
                    el('div', { class: 'cardPadder cardPadder-overflowPortrait' }),
                    image),
                el('div', { class: 'cardText cardTextCentered cardText-first', title: manga.title, onclick: open }, title),
                el('div', { class: 'cardText cardTextCentered cardText-secondary' }, el('bdi', {}, cardDetails(manga) || '\u00a0'))));
        return card;
    }

    /** Le défilement et les flèches viennent du composant « emby-scroller » de Jellyfin. */
    function nativeRow(cards) {
        const scroller = document.createElement('div', 'emby-scroller');
        scroller.className = 'padded-top-focusscale padded-bottom-focusscale emby-scroller';
        scroller.dataset.horizontal = 'true';
        scroller.dataset.centerfocus = 'card';
        const items = el('div', { class: 'focuscontainer-x itemsContainer scrollSlider' }, ...cards);
        // Jellyfin les appelle sur chaque rangée de l'accueil en le quittant ou en y revenant : sans elles, il plante.
        items.pause = items.resume = () => Promise.resolve();
        scroller.append(items);
        return scroller;
    }

    /** Une fois retiré de la page, ce composant ne défile plus et double ses flèches : on en recrée un avec les mêmes affiches. */
    function renewRow(section) {
        const scroller = section.querySelector('.emby-scroller');
        if (!scroller) return;
        for (const buttons of section.querySelectorAll('.emby-scrollbuttons')) buttons.remove();
        scroller.replaceWith(nativeRow([...scroller.querySelectorAll('.card')]));
    }

    function attach(section, insert) {
        section.remove();
        renewRow(section);
        insert();
    }

    function nativeSection(output) {
        return el('div', { class: 'verticalSection emby-scroller-container mgr-native' },
            el('h2', { class: 'sectionTitle sectionTitle-cards focuscontainer-x padded-left padded-right' }, 'Mangas'),
            output);
    }

    /**
     * Place la section sous les résultats de Seerr, dans la section de Jellyfin Enhanced : il remet la sienne
     * en dernier dans la page, et deux sections voisines se déplaceraient l'une l'autre en boucle.
     */
    function placeNative(searchPage, section) {
        const parent = searchPage.querySelector('.jellyseerr-section') || searchPage;
        if (parent.lastElementChild === section) return;
        attach(section, () => parent.append(section));
    }

    function syncNative() {
        const searchPage = document.querySelector('#searchPage:not(.hide)');
        const query = searchPage?.querySelector('#searchTextInput')?.value.trim() || '';
        if (!access.allowed || query.length < 2 || document.documentElement.classList.contains('layout-tv')) {
            resetNative();
            return;
        }
        const filter = searchPage.querySelector('.smart-search-btn.active');
        if (filter && !MANGA_FILTERS.includes(filter.id)) {
            native.section?.remove();
            return;
        }
        if (query !== native.query) {
            resetNative();
            const output = el('div', { class: 'mgr-native-results', 'aria-live': 'polite' }, message('Recherche en cours…'));
            const section = nativeSection(output);
            native.query = query;
            native.section = section;
            native.timer = setTimeout(() => showResults(query, output, results => nativeRow(results.map(nativeCard)), () => native.section === section), 500);
        }
        placeNative(searchPage, native.section);
    }

    // --- Page d'accueil ---------------------------------------------------

    const SHELVES = {
        popular: 'Mangas populaires',
        recommendations: 'Mangas recommandés pour toi',
        updates: 'Mangas mis à jour récemment'
    };
    const HOME_LIFETIME = 15 * 60 * 1000;
    const HOME_RETRY = 60 * 1000;
    const home = { key: null, owner: null, time: 0, sections: [] };

    async function loadHome() {
        const key = access.key;
        home.key = key;
        const started = home.time = Date.now();
        let shelves = [];
        try {
            shelves = await api('Discover');
        } catch {
            // L'accueil reste utilisable sans Mangarr : on garde les rangées de la personne et on réessaie bientôt, sans message.
            if (access.key !== key || home.time !== started) return;
            if (home.owner !== key) clearHome();
            home.key = key;
            home.time = Date.now() - HOME_LIFETIME + HOME_RETRY;
            setTimeout(syncHome, HOME_RETRY + 1000);
            return;
        }
        if (access.key !== key || home.time !== started) return;
        home.owner = key;
        for (const { section } of home.sections) section.remove();
        home.sections = shelves.map(shelf => {
            const mangas = shelf.items.map(manga => ({ ...manga, altTitles: [] }));
            const section = el('div', { class: 'verticalSection emby-scroller-container mgr-home', 'data-category': 'none' },
                el('div', { class: 'sectionTitleContainer sectionTitleContainer-cards padded-left' },
                    el('h2', { class: 'sectionTitle sectionTitle-cards' }, SHELVES[shelf.id])),
                nativeRow(mangas.map(nativeCard)));
            return { shelf: shelf.id, section };
        });
        syncHome();
    }

    const orderOf = node => Number(getComputedStyle(node).order) || 0;

    /** Emplacement vide que Home Screen Sections réserve à une rangée quand elle est activée pour la personne. */
    const homeSlot = (container, shelf) => container.querySelector(`:scope > .Mangarr-${shelf}[data-page]`);

    /** Place `section` juste après `previous`, ou en tête, sans y toucher si elle y est déjà. */
    function placeAfter(container, previous, section, order) {
        if (section.style.order !== order) section.style.order = order;
        const inPlace = section.parentElement === container
            && (previous ? previous.nextElementSibling === section : container.firstElementChild === section);
        if (!inPlace) attach(section, () => (previous ? previous.after(section) : container.prepend(section)));
    }

    /**
     * Range chaque rangée selon son numéro. KefinTweaks et Home Screen Sections numérotent leurs sections avec la
     * propriété CSS « order » et les ajoutent au fur et à mesure. L'accueil d'origine n'a pas de numéros : on compte.
     */
    function placeByOrder(container, sections) {
        const others = [...container.children]
            .filter(node => !node.classList.contains('mgr-home') && node.id !== 'discovery-loading-indicator' && node.offsetHeight > 0);
        const numbered = getComputedStyle(container).display === 'flex' && others.some(node => orderOf(node) !== 0);
        if (numbered) others.sort((a, b) => orderOf(a) - orderOf(b)); // tri stable
        const last = new Map(); // dernière rangée posée après chaque section
        for (const { shelf, section } of [...sections].sort((a, b) => access.home[a.shelf] - access.home[b.shelf])) {
            const wanted = access.home[shelf];
            const before = numbered ? others.findLast(node => orderOf(node) <= wanted) : others[Math.min(wanted, others.length) - 1];
            placeAfter(container, last.get(before) || before, section, numbered ? String(wanted) : '');
            last.set(before, section);
        }
    }

    function clearHome() {
        for (const { section } of home.sections) section.remove();
        home.sections = [];
        home.key = null;
    }

    /** Au retour sur l'accueil, les réglages ont pu changer sans que la page soit rechargée. */
    async function refreshHomeSettings() {
        const { key, time } = access;
        if (!access.allowed || Date.now() - time < 3000) return;
        access.time = Date.now();
        try {
            const me = await api('Me');
            if (access.key !== key) return;
            const changed = me.homeSections !== access.homeSections || Object.keys(me.home).join() !== Object.keys(access.home).join();
            access.home = me.home;
            access.homeSections = me.homeSections;
            if (changed) home.key = null; // les rangées à demander ne sont plus les mêmes
            syncHome();
        } catch {
            // Serveur injoignable : on garde les réglages connus.
        }
    }

    function syncHome() {
        const container = document.querySelector('.homePage:not(.hide) #homeTab .sections, .libraryPage:not(.hide) .homeSectionsContainer');
        if (container && !home.shown) refreshHomeSettings();
        home.shown = !!container;
        const active = access.homeSections || Object.keys(access.home).length > 0;
        if (!access.allowed || !active || document.documentElement.classList.contains('layout-tv')) {
            clearHome();
            return;
        }
        if (!container) return;
        // Chaque personne peut se passer de Home Screen Sections : seules ses sections ont « data-page ».
        const managed = access.homeSections && !!container.querySelector(':scope > [data-page]');
        // Aucune rangée activée : Mangarr n'est pas appelé, ce qui créerait un compte pour rien.
        if (managed ? !container.querySelector(':scope > [class*="Mangarr-"][data-page]') : !Object.keys(access.home).length) {
            for (const { section } of home.sections) section.remove();
            return;
        }
        if (home.key !== access.key || Date.now() - home.time > HOME_LIFETIME) loadHome();
        if (!managed) {
            const wanted = home.sections.filter(({ shelf }) => shelf in access.home);
            for (const { shelf, section } of home.sections) if (!(shelf in access.home)) section.remove();
            // Tant que l'accueil est vide, il n'est pas encore construit : on attend ses premières sections.
            if (wanted.length && container.childElementCount) placeByOrder(container, wanted);
            return;
        }
        for (const { shelf, section } of home.sections) {
            const slot = homeSlot(container, shelf);
            if (slot) placeAfter(container, slot, section, String(orderOf(slot)));
            else section.remove();
        }
    }

    // --- Fiche et demande -------------------------------------------------

    /**
     * Une source ne donne que le titre d'un manga populaire. Le serveur retrouve sa fiche quand un seul manga porte
     * exactement ce titre ; sinon, on laisse la personne choisir dans la recherche.
     */
    async function openPopular(manga, card) {
        const dialog = el('dialog', { class: 'mgr-dialog', 'aria-label': manga.title },
            el('button', { type: 'button', class: 'mgr-icon mgr-dialog-close', 'aria-label': 'Fermer', onclick: () => dialog.close() }, icon('close')),
            el('div', { class: 'mgr-details' },
                cover(manga),
                el('div', { class: 'mgr-details-text' }, el('h2', {}, manga.title), message('Recherche de la fiche…'))));
        dialog.addEventListener('click', event => { if (event.target === dialog) dialog.close(); });
        dialog.addEventListener('keydown', event => { if (event.key !== 'Escape') event.stopPropagation(); });
        dialog.addEventListener('close', () => dialog.remove());
        document.body.append(dialog);
        dialog.showModal();
        let found = null;
        try {
            found = (await api(`Discover/Match?title=${encodeURIComponent(manga.title)}`)).manga;
        } catch {
            // La page de recherche affichera la cause de la panne.
        }
        if (!dialog.open) return; // fermée pendant l'attente
        dialog.close();
        if (!found) {
            openPage(manga.title);
            return;
        }
        found.inLibrary ||= manga.inLibrary;
        if (!found.coverUrl) found.cover = manga.cover;
        openDetails(found, card, ({ inLibrary, requestStatus, requestedByMe }) => nativeCard({ ...manga, inLibrary, requestStatus, requestedByMe }), manga.title);
    }

    /** @param query Titre à chercher si la fiche, trouvée automatiquement, n'est pas la bonne. */
    function openDetails(manga, card, buildCard = resultCard, query = null) {
        const dialog = el('dialog', { class: 'mgr-dialog', 'aria-label': manga.title });
        const close = () => dialog.close();
        const actions = el('div', { class: 'mgr-actions' });
        const facts = [manga.year || null, manga.format, PUBLICATION[manga.status], ...manga.genres].filter(Boolean);

        function renderActions(error) {
            const state = badge(manga);
            const canRequest = !manga.inLibrary && !manga.requestedByMe;
            const parts = [];
            if (error) parts.push(message(error, true));
            if (state) parts.push(state);
            if (canRequest) {
                const note = el('input', { type: 'text', class: 'mgr-input', maxlength: 500, placeholder: 'Message pour l\'administrateur (facultatif)', 'aria-label': 'Message pour l\'administrateur' });
                const send = el('button', { type: 'button', class: 'mgr-button mgr-primary' }, manga.requestStatus ? 'Demander aussi' : 'Demander');
                send.addEventListener('click', async () => {
                    send.disabled = true;
                    send.textContent = 'Envoi…';
                    try {
                        const request = await api('Requests', { method: 'POST', body: { moduleId: manga.moduleId, id: manga.id, note: note.value.trim() } });
                        manga.requestStatus = request.status;
                        manga.requestedByMe = true;
                        renderActions();
                    } catch (failure) {
                        if (failure.code === 'already_available') manga.inLibrary = true;
                        renderActions(failure.message);
                    }
                    const updated = buildCard(manga);
                    card.replaceWith(updated);
                    card = updated;
                });
                parts.push(note, send);
            }
            actions.replaceChildren(...parts);
        }

        renderActions();
        dialog.append(
            el('button', { type: 'button', class: 'mgr-icon mgr-dialog-close', 'aria-label': 'Fermer', onclick: close }, icon('close')),
            el('div', { class: 'mgr-details' },
                cover(manga),
                el('div', { class: 'mgr-details-text' },
                    el('h2', {}, manga.title),
                    manga.altTitles.length ? el('p', { class: 'mgr-meta' }, manga.altTitles.join(' · ')) : null,
                    el('p', { class: 'mgr-meta' }, facts.join(' · ')),
                    el('p', { class: 'mgr-description' }, plainText(manga.description) || 'Pas de description.'),
                    manga.local ? null : el('p', { class: 'mgr-meta' }, `Trouvé sur ${manga.providers.join(', ')}. `,
                        manga.url ? el('a', { href: manga.url, target: '_blank', rel: 'noopener noreferrer' }, 'Voir la fiche') : null),
                    actions,
                    query ? el('p', { class: 'mgr-meta mgr-other' }, 'Ce n\'est pas le bon manga ? ',
                        el('button', { type: 'button', class: 'mgr-link', onclick: () => { close(); openPage(query); } }, 'Voir les autres résultats')) : null)));
        dialog.addEventListener('click', event => { if (event.target === dialog) close(); });
        dialog.addEventListener('keydown', event => { if (event.key !== 'Escape') event.stopPropagation(); });
        dialog.addEventListener('close', () => { dialog.remove(); (card.querySelector('.focusable') || card).focus(); });
        (page || document.body).append(dialog);
        dialog.showModal();
    }

    // --- Mes demandes -----------------------------------------------------

    // Texte de Mangarr quand aucune source ne ressemble assez au titre demandé.
    const UNSURE = 'No confident source match';

    function requestReason(request) {
        if (request.canConfirm) {
            return !request.reason || request.reason.startsWith(UNSURE)
                ? 'Mangarr n\'est pas sûr de la série : choisis la bonne pour lancer le téléchargement.'
                : `Mangarr n'a pas pu l'ajouter tout seul : ${request.reason}`;
        }
        return request.reason ? `Motif : ${request.reason}` : null;
    }

    const languageNames = new Intl.DisplayNames(['fr'], { type: 'language' });

    function languageName(code) {
        if (!code || code === 'all' || code === 'multi') return 'Plusieurs langues';
        try {
            return languageNames.of(code);
        } catch {
            return code;
        }
    }

    function candidateCard(candidate, picked, onChange) {
        const { choice } = candidate;
        const rank = el('span', { class: 'mgr-badge mgr-available', hidden: true });
        const picture = cover(candidate);
        picture.append(rank);
        const card = el('button', { type: 'button', class: 'mgr-card mgr-choice', 'aria-pressed': 'false' },
            picture,
            el('span', { class: 'mgr-title' }, choice.title),
            el('span', { class: 'mgr-meta' }, `${choice.sourceName} · ${languageName(choice.lang)}`),
            el('span', { class: 'mgr-meta' }, [
                candidate.chapters === null ? null : `${candidate.chapters} chapitre${candidate.chapters > 1 ? 's' : ''}`,
                candidate.score === null ? null : `titre proche à ${candidate.score}\u00a0%`
            ].filter(Boolean).join(' · ')));
        card.addEventListener('click', () => {
            const index = picked.indexOf(candidate);
            if (index >= 0) picked.splice(index, 1);
            else if (picked.length < 10) picked.push(candidate);
            onChange();
        });
        return {
            card,
            update() {
                const index = picked.indexOf(candidate);
                card.setAttribute('aria-pressed', String(index >= 0));
                rank.hidden = index < 0;
                rank.textContent = index === 0 ? 'Source principale' : `Source ${index + 1}`;
            }
        };
    }

    /** Fait choisir la bonne série parmi celles des sources, avec la possibilité de chercher un autre titre. */
    function openConfirmation(request) {
        const dialog = el('dialog', { class: 'mgr-dialog', 'aria-labelledby': 'mgr-confirm-title' });
        const input = el('input', { type: 'search', class: 'mgr-input', value: request.title, 'aria-label': 'Titre à chercher', maxlength: 200, enterkeyhint: 'search', autocomplete: 'off' });
        const form = el('form', { class: 'mgr-search', role: 'search' }, input, el('button', { type: 'submit', class: 'mgr-button' }, 'Rechercher'));
        const output = el('div', { 'aria-live': 'polite' });
        const problem = el('div', {});
        const accept = el('button', { type: 'button', class: 'mgr-button mgr-primary', disabled: true }, 'Confirmer cette série');
        let picked = [];
        let run = 0;

        async function find() {
            const current = ++run;
            picked = [];
            accept.disabled = true;
            problem.replaceChildren();
            output.replaceChildren(message('Recherche dans les sources… Cela peut prendre une minute.'));
            let found;
            try {
                found = await api(`Requests/${request.id}/Candidates?q=${encodeURIComponent(input.value.trim() || request.title)}`);
            } catch (error) {
                if (current === run) output.replaceChildren(message(error.message, true));
                return;
            }
            if (current !== run) return;
            const mine = picked;
            const cards = found.items.map(candidate => candidateCard(candidate, mine, () => {
                for (const item of cards) item.update();
                accept.disabled = !mine.length;
            }));
            const notes = [];
            if (found.failedSources.length) notes.push(`Sans réponse : ${found.failedSources.join(', ')}.`);
            if (found.incomplete) notes.push('Toutes les sources n\'ont pas pu être interrogées. Relance la recherche pour continuer.');
            output.replaceChildren(
                cards.length ? el('div', { class: 'mgr-grid' }, ...cards.map(item => item.card)) : message('Aucune série trouvée. Essaie un autre titre, par exemple en anglais ou en japonais.'),
                ...(notes.length ? [message(notes.join(' '))] : []));
        }

        form.addEventListener('submit', event => {
            event.preventDefault();
            input.blur();
            find();
        });
        accept.addEventListener('click', async () => {
            const choices = picked.map(candidate => candidate.choice);
            const locked = [accept, ...dialog.querySelectorAll('.mgr-choice, .mgr-search button')];
            for (const button of locked) button.disabled = true;
            problem.replaceChildren(message('Ajout de la série…'));
            try {
                await api(`Requests/${request.id}/Confirm`, { method: 'POST', body: { choices } });
                dialog.close();
                if (page) loadRequests();
            } catch (error) {
                problem.replaceChildren(message(error.message, true));
                for (const button of locked) button.disabled = false;
            }
        });
        dialog.append(
            el('button', { type: 'button', class: 'mgr-icon mgr-dialog-close', 'aria-label': 'Fermer', onclick: () => dialog.close() }, icon('close')),
            el('div', { class: 'mgr-confirm-head' },
                cover(request),
                el('div', {},
                    el('h2', { id: 'mgr-confirm-title' }, 'Quelle est la bonne série ?'),
                    el('p', {}, el('strong', {}, request.title), request.year ? ` (${request.year})` : null, ' ',
                        request.url ? el('a', { href: request.url, target: '_blank', rel: 'noopener noreferrer' }, 'Voir la fiche') : null),
                    el('p', { class: 'mgr-meta' }, 'Compare la couverture et le titre. Tu peux choisir plusieurs sources : la première sert au téléchargement, les autres de secours ou pour une autre langue.'))),
            form,
            output,
            el('div', { class: 'mgr-actions mgr-confirm-actions' }, accept, problem));
        dialog.addEventListener('click', event => { if (event.target === dialog) dialog.close(); });
        dialog.addEventListener('keydown', event => { if (event.key !== 'Escape') event.stopPropagation(); });
        dialog.addEventListener('close', () => { run++; dialog.remove(); });
        page.append(dialog);
        dialog.showModal();
        dialog.querySelector('.mgr-dialog-close').focus();
        find();
    }

    function countWaiting(requests) {
        const count = requests.filter(request => request.canConfirm).length;
        page.querySelector('#mgr-tab-requests').textContent = count ? `Mes demandes (${count})` : 'Mes demandes';
    }

    const chapters = count => `${count} chapitre${count > 1 ? 's' : ''}`;

    function progressText({ state, done, total, failed, chapter, page: current, pages }) {
        const label = { downloading: 'Téléchargement', waiting: 'En file d\'attente', paused: 'Téléchargement en pause', failed: 'Téléchargement arrêté' }[state];
        return [
            `${label} : ${done} sur ${chapters(total)}`,
            chapter ? `chapitre ${chapter}${pages ? `, page ${current} sur ${pages}` : ', finalisation'}` : null,
            failed ? `${chapters(failed)} en échec` : null
        ].filter(Boolean).join(' · ');
    }

    /** Barre de progression d'une demande, mise à jour sans reconstruire la ligne. */
    function progressBar(title) {
        const fill = el('span', {});
        const bar = el('div', { class: 'mgr-progress', role: 'progressbar', 'aria-valuemin': 0, 'aria-valuemax': 100, 'aria-label': `Téléchargement de ${title}` }, fill);
        const text = el('span', { class: 'mgr-meta' });
        const box = el('div', { class: 'mgr-download', hidden: true }, bar, text);
        return {
            box,
            update(progress) {
                box.hidden = !progress;
                if (!progress) return;
                box.dataset.state = progress.state;
                fill.style.width = `${progress.percent}%`;
                bar.setAttribute('aria-valuenow', progress.percent);
                text.textContent = progressText(progress);
            }
        };
    }

    function requestRow(request, bars) {
        const withdraw = el('button', { type: 'button', class: 'mgr-button' }, 'Annuler');
        askTwice(withdraw, 'Confirmer l\'annulation', async () => {
            await api(`Requests/${request.id}`, { method: 'DELETE' });
            loadRequests();
        });
        const date = new Date(request.createdAt).toLocaleDateString('fr-FR', { day: 'numeric', month: 'long', year: 'numeric' });
        const download = progressBar(request.title);
        download.update(request.progress);
        bars.set(request.id, download);
        return el('li', { class: 'mgr-request' },
            cover(request),
            el('div', { class: 'mgr-request-text' },
                el('strong', {}, request.title),
                el('span', { class: 'mgr-meta' }, `Demandé le ${date}`),
                requestReason(request) ? el('span', { class: 'mgr-meta' }, requestReason(request)) : null,
                el('span', { class: `mgr-badge mgr-${request.partial ? 'partial' : request.status}` }, request.canConfirm ? 'À confirmer' : request.partial ? 'Partiellement disponible' : STATUS[request.status] || request.status),
                download.box),
            request.canConfirm ? el('button', { type: 'button', class: 'mgr-button mgr-primary', onclick: () => openConfirmation(request) }, 'Choisir la série') : null,
            request.status === 'pending' ? withdraw : null);
    }

    let requestsTimer = 0;
    let requestsRun = 0;
    let shownRequests = { key: null, bars: new Map() };

    /** Suit de près un téléchargement en cours, et de plus loin une demande qui peut encore avancer. */
    function followRequests(requests) {
        const delay = requests.some(request => request.progress && request.progress.state !== 'failed') ? 5000
            : requests.some(request => request.partial || request.status === 'pending' || request.status === 'approved') ? 20000 : 0;
        if (delay) requestsTimer = setTimeout(() => loadRequests(true), delay);
    }

    /** @param quiet Mise à jour en arrière-plan : une erreur ou un choix en cours laisse la liste telle quelle. */
    async function loadRequests(quiet = false) {
        clearTimeout(requestsTimer);
        const run = ++requestsRun;
        const current = page;
        const visible = () => page === current && page && run === requestsRun && !page.querySelector('#mgr-panel-requests').hidden;
        if (!visible()) return;
        const output = page.querySelector('.mgr-requests');
        if (quiet && (document.hidden || page.querySelector('dialog[open], #mgr-panel-requests [data-confirm=yes]'))) {
            requestsTimer = setTimeout(() => loadRequests(true), 5000);
            return;
        }
        if (!output.childElementCount) output.replaceChildren(message('Chargement…'));
        try {
            const requests = await api('Requests');
            if (!visible()) return;
            // Un choix commencé pendant la réponse ne doit pas disparaître.
            if (quiet && page.querySelector('dialog[open], #mgr-panel-requests [data-confirm=yes]')) {
                followRequests(requests);
                return;
            }
            countWaiting(requests);
            const key = JSON.stringify(requests.map(({ progress, ...rest }) => rest));
            if (quiet && key === shownRequests.key && output.querySelector('ul')) {
                for (const request of requests) shownRequests.bars.get(request.id).update(request.progress);
            } else {
                shownRequests = { key, bars: new Map() };
                output.replaceChildren(requests.length
                    ? el('ul', {}, ...requests.map(request => requestRow(request, shownRequests.bars)))
                    : message('Tu n\'as pas encore demandé de manga.'));
            }
            followRequests(requests);
        } catch (error) {
            if (!visible()) return;
            if (quiet) requestsTimer = setTimeout(() => loadRequests(true), 20000);
            else output.replaceChildren(message(error.message, true));
        }
    }

    // --- Applications de lecture ------------------------------------------

    /** Le presse-papiers moderne n'existe qu'en HTTPS : en HTTP, on copie la sélection du champ. */
    async function copy(input) {
        try {
            await navigator.clipboard.writeText(input.value);
            return true;
        } catch {
            input.focus();
            input.select();
            input.setSelectionRange(0, input.value.length);
            return document.execCommand('copy');
        }
    }

    function copyField(label, value) {
        const input = el('input', { type: 'text', class: 'mgr-input', readonly: true, value, 'aria-label': label });
        const button = el('button', { type: 'button', class: 'mgr-button' }, 'Copier');
        button.addEventListener('click', async () => { button.textContent = await copy(input) ? 'Copié' : 'Sélectionné'; });
        return el('div', { class: 'mgr-field' }, el('span', {}, label), el('div', { class: 'mgr-field-row' }, input, button));
    }

    function keyRow(key) {
        const day = value => new Date(value).toLocaleDateString('fr-FR', { day: 'numeric', month: 'long', year: 'numeric' });
        const remove = el('button', { type: 'button', class: 'mgr-button', 'aria-label': `Supprimer la clé ${key.comment}` }, 'Supprimer');
        askTwice(remove, 'Confirmer : l\'application sera déconnectée', async () => {
            await api(`ReadingKeys/${key.id}`, { method: 'DELETE' });
            if (created?.id === key.id) created = null;
            loadReading();
        });
        return el('li', { class: 'mgr-request' },
            el('div', { class: 'mgr-request-text' },
                el('strong', {}, key.comment || 'Application'),
                el('span', { class: 'mgr-meta' }, key.lastUsedAt
                    ? `Dernière utilisation le ${day(key.lastUsedAt)}${key.lastClient ? ` avec ${key.lastClient}` : ''}`
                    : `Créée le ${day(key.createdAt)}, jamais utilisée`)),
            remove);
    }

    /** Clé tout juste créée. Mangarr ne la redonne pas : elle reste affichée tant que la page Mangas est ouverte. */
    let created = null;

    async function loadReading() {
        const output = page.querySelector('.mgr-reading');
        if (!output.childElementCount) output.replaceChildren(message('Chargement…'));
        let reading;
        try {
            reading = await api('Reading');
        } catch (error) {
            if (!page) return;
            // Une clé créée n'est affichée qu'une fois : elle reste visible même si la liste ne se charge pas.
            output.replaceChildren(...(created ? [createdKey(created.key, '')] : []), message(error.message, true));
            return;
        }
        if (!page) return;
        if (!reading.enabled) {
            output.replaceChildren(message('Les applications de lecture sont désactivées dans Mangarr. Un administrateur peut les activer dans Settings → Reading apps.'));
            return;
        }
        const name = el('input', { type: 'text', class: 'mgr-input', maxlength: 60, required: true, placeholder: 'Nom de l\'appareil, par exemple iPhone', 'aria-label': 'Nom de l\'appareil', autocomplete: 'off' });
        const send = el('button', { type: 'submit', class: 'mgr-button mgr-primary' }, 'Créer une clé');
        const form = el('form', { class: 'mgr-search' }, name, send);
        form.addEventListener('submit', async event => {
            event.preventDefault();
            if (!name.value.trim()) return;
            send.disabled = true;
            try {
                const current = page;
                const key = await api('ReadingKeys', { method: 'POST', body: { name: name.value.trim() } });
                if (page !== current) return;
                created = key;
                loadReading();
            } catch (error) {
                form.after(message(error.message, true));
                send.disabled = false;
            }
        });
        output.replaceChildren(...[
            el('p', { class: 'mgr-message' }, 'Lis tes mangas sur ton téléphone avec Paperback, Mihon ou une autre application compatible Komga. Crée une clé par appareil.'),
            created ? createdKey(created.key, reading.address) : null,
            form,
            reading.keys.length ? el('ul', {}, ...reading.keys.map(keyRow)) : null
        ].filter(Boolean));
    }

    function createdKey(key, address) {
        return el('div', { class: 'mgr-new-key', role: 'status' },
            el('strong', {}, 'Clé créée. Copie-la maintenant : elle ne sera plus affichée.'),
            address ? copyField('Adresse du serveur', address)
                : el('p', { class: 'mgr-meta' }, 'Demande l\'adresse du serveur à ton administrateur : elle se règle dans Mangarr, dans Settings → Reading apps.'),
            copyField('Mot de passe ou clé API', key),
            el('p', { class: 'mgr-meta' }, 'Dans Paperback, ajoute l\'extension Komga. Le nom d\'utilisateur est libre : mets par exemple ton prénom.'));
    }

    // --- Se connecter à Mangarr avec Jellyfin -----------------------------

    /** Mangarr renvoie vers Jellyfin avec sa demande dans l'adresse. Elle est gardée le temps de se connecter à Jellyfin. */
    function keepSignIn() {
        const url = new URL(location.href);
        const query = url.searchParams.get(SIGN_IN_KEY);
        if (!query) return;
        sessionStorage.setItem(SIGN_IN_KEY, JSON.stringify({ query, time: Date.now() }));
        url.searchParams.delete(SIGN_IN_KEY);
        history.replaceState(history.state, '', url);
    }

    function takeSignIn() {
        const saved = JSON.parse(sessionStorage.getItem(SIGN_IN_KEY) || 'null');
        sessionStorage.removeItem(SIGN_IN_KEY);
        return saved && Date.now() - saved.time < SIGN_IN_DELAY ? saved.query : null;
    }

    function confirmSignIn(query, name) {
        const dialog = el('dialog', { class: 'mgr-dialog mgr-sign-in', 'aria-labelledby': 'mgr-sign-in-title' });
        const output = el('div', { 'aria-live': 'polite' });
        const accept = el('button', { type: 'button', class: 'mgr-button mgr-primary' }, 'Continuer');
        accept.addEventListener('click', async () => {
            accept.disabled = true;
            try {
                location.assign((await api('Oidc/Approve', { method: 'POST', body: { query } })).url);
            } catch (error) {
                output.replaceChildren(message(error.message, true));
                accept.disabled = false;
            }
        });
        dialog.append(
            el('h2', { id: 'mgr-sign-in-title' }, 'Ouvrir Mangarr'),
            el('p', {}, `Tu vas te connecter à Mangarr en tant que ${name}.`),
            output,
            el('div', { class: 'mgr-actions' }, accept, el('button', { type: 'button', class: 'mgr-button', onclick: () => dialog.close() }, 'Annuler')));
        dialog.addEventListener('keydown', event => event.stopPropagation());
        dialog.addEventListener('close', () => dialog.remove());
        document.body.append(dialog);
        dialog.showModal();
    }

    // --- Page -------------------------------------------------------------

    function showTab(name) {
        for (const tab of page.querySelectorAll('[role=tab]')) {
            const selected = tab.dataset.tab === name;
            tab.setAttribute('aria-selected', String(selected));
            page.querySelector(`#mgr-panel-${tab.dataset.tab}`).hidden = !selected;
        }
        if (name === 'requests') loadRequests();
        if (name === 'reading') loadReading();
    }

    function buildPage() {
        const input = el('input', { type: 'search', class: 'mgr-input', placeholder: 'Titre du manga', 'aria-label': 'Titre du manga', maxlength: 200, enterkeyhint: 'search', autocomplete: 'off' });
        const form = el('form', { class: 'mgr-search', role: 'search' }, input,
            el('button', { type: 'submit', class: 'mgr-button mgr-primary' }, 'Rechercher'));
        form.addEventListener('submit', event => {
            event.preventDefault();
            input.blur();
            search(input.value.trim());
        });
        const tab = (name, label) => el('button', { type: 'button', role: 'tab', id: `mgr-tab-${name}`, 'data-tab': name, 'aria-controls': `mgr-panel-${name}`, onclick: () => showTab(name) }, label);
        return el('div', { id: 'mangarrPage', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'Mangas' },
            el('header', { class: 'mgr-header' },
                el('button', { type: 'button', class: 'mgr-icon', 'aria-label': 'Retour', onclick: () => history.back() }, icon('arrow_back')),
                el('h1', {}, 'Mangas'),
                el('div', { class: 'mgr-tabs', role: 'tablist' }, tab('search', 'Rechercher'), tab('requests', 'Mes demandes'), tab('reading', 'Applications'))),
            el('main', { class: 'mgr-main' },
                el('section', { id: 'mgr-panel-search', role: 'tabpanel', 'aria-labelledby': 'mgr-tab-search' }, form, el('div', { class: 'mgr-results', 'aria-live': 'polite' })),
                el('section', { id: 'mgr-panel-requests', role: 'tabpanel', 'aria-labelledby': 'mgr-tab-requests', hidden: true }, el('div', { class: 'mgr-requests' })),
                el('section', { id: 'mgr-panel-reading', role: 'tabpanel', 'aria-labelledby': 'mgr-tab-reading', hidden: true }, el('div', { class: 'mgr-reading' }))));
    }

    function showPage() {
        if (page) return;
        lastFocus = document.activeElement;
        page = buildPage();
        // Évite que les raccourcis clavier de Jellyfin réagissent à la saisie.
        page.addEventListener('keydown', event => {
            event.stopPropagation();
            if (event.key === 'Escape' && !page.querySelector('dialog[open]')) history.back();
        });
        document.body.append(page);
        document.documentElement.classList.add('mgr-open');
        showTab('search');
        // Signale dès l'ouverture les demandes qui attendent un choix. Sans réponse, l'onglet reste tel quel.
        api('Requests').then(requests => { if (page) countWaiting(requests); }).catch(() => {});
        page.querySelector('input').focus();
    }

    function hidePage() {
        if (!page) return;
        searchRun++;
        created = null;
        page.remove();
        page = null;
        document.documentElement.classList.remove('mgr-open');
        lastFocus?.focus?.();
    }

    /** L'entrée d'historique garde l'adresse de Jellyfin : le bouton Retour ferme simplement la page. */
    function openPage(query) {
        if (page) return;
        history.pushState({ ...history.state, [HISTORY_KEY]: true }, '');
        showPage();
        if (!query) return;
        const input = page.querySelector('input');
        input.value = query;
        input.blur();
        search(query);
    }

    const syncWithHistory = () => (history.state?.[HISTORY_KEY] && access.allowed ? showPage() : hidePage());

    // --- Accès à la page --------------------------------------------------

    /** Reprend les classes du bouton voisin : le thème l'habille alors comme ceux de Jellyfin. */
    function headerButton(group) {
        const neighbour = [...group.children].find(c => c.classList.contains('MuiIconButton-root'));
        const className = neighbour ? [...neighbour.classList].filter(c => !c.startsWith('Mui-')).join(' ') : 'mgr-modern';
        return el('button', { type: 'button', class: `mgr-open-button ${className}`, title: 'Mangas', 'aria-label': 'Mangas', onclick: () => openPage() }, icon('menu_book'));
    }

    function menuLink() {
        const link = document.createElement('a', 'emby-linkbutton');
        link.classList.add('navMenuOption', 'lnkMediaFolder', 'emby-button', 'mgr-menu');
        link.href = '#';
        link.append(
            el('span', { class: 'material-icons navMenuOptionIcon menu_book', 'aria-hidden': 'true' }),
            el('span', { class: 'sectionName navMenuOptionText' }, 'Mangas'));
        link.addEventListener('click', event => {
            event.preventDefault();
            openPage();
        });
        return link;
    }

    /** Entrée du menu moderne, avec les classes d'une entrée voisine pour que le thème l'habille comme elle. */
    function modernMenuLink(list) {
        const model = [...list.querySelectorAll('.MuiListItem-root')].pop();
        const like = (selector, tag, attributes, ...children) => {
            const source = selector ? model?.querySelector(selector) : model;
            const classes = [...(source?.classList ?? [])].filter(c => !c.startsWith('Mui-')).join(' ');
            return el(tag, { ...attributes, class: `${classes} ${attributes.class ?? ''}`.trim() }, ...children);
        };
        const link = like('.MuiListItemButton-root', 'a', { href: '#' },
            like('.MuiListItemIcon-root', 'div', {},
                like('.MuiListItemIcon-root > *', 'span', { class: 'material-icons menu_book', 'aria-hidden': 'true' })),
            like('.MuiListItemText-root', 'div', {}, like('.MuiListItemText-root > *', 'span', {}, 'Mangas')));
        link.addEventListener('click', event => {
            event.preventDefault();
            openPage();
        });
        return el('ul', { class: `${list.className} mgr-menu` }, like('', 'li', {}, link));
    }

    /**
     * Ajoute « Mangas » au menu, juste après Accueil et les liens personnalisés : KefinTweaks y range « Games »,
     * et le groupe de Jellyfin Enhanced vient ensuite.
     */
    function placeMenu() {
        // La disposition moderne garde l'ancien menu dans la page, mais rien ne permet de l'ouvrir.
        const drawer = document.querySelector('.MuiAppBar-root') ? null : document.querySelector('.mainDrawer-scrollContainer');
        const modern = document.body.classList.contains('dashboardDocument') ? null : document.querySelector('.MuiDrawer-paper');
        const previous = modern ? modern.querySelector('ul') : drawer?.querySelector('.customMenuOptions');
        if (!previous) return false;
        const link = document.querySelector('.mgr-menu') || (modern ? modernMenuLink(previous) : menuLink());
        if (previous.nextElementSibling !== link) previous.after(link);
        return true;
    }

    /** La disposition moderne de Jellyfin n'a pas de menu sur grand écran : l'icône y reste le seul accès. */
    function placeButtons() {
        if (placeMenu()) {
            for (const button of document.querySelectorAll('.mgr-open-button')) button.remove();
            return;
        }
        for (const toolbar of document.querySelectorAll('.MuiAppBar-root .MuiToolbar-root')) {
            // Le groupe de boutons (lecture, recherche) précède le menu de l'utilisateur.
            const group = [...toolbar.children].reverse().find(c => getComputedStyle(c).justifyContent === 'flex-end');
            if (group && !group.querySelector('.mgr-open-button')) group.prepend(headerButton(group));
        }
    }

    function removeButtons() {
        for (const button of document.querySelectorAll('.mgr-open-button, .mgr-menu')) button.remove();
    }

    async function refresh() {
        const client = window.ApiClient;
        const token = client?.accessToken?.();
        const key = token ? `${client.serverAddress()}|${token}` : null;
        if (key !== access.key) {
            access = { key, time: Date.now(), allowed: false, home: {}, homeSections: false };
            hidePage();
            removeButtons();
            if (key) {
                try {
                    const me = await api('Me');
                    if (access.key !== key) return;
                    access.allowed = me.allowed && me.configured;
                    access.home = me.home;
                    access.homeSections = me.homeSections;
                    const signIn = takeSignIn();
                    if (signIn) confirmSignIn(signIn, me.name);
                } catch {
                    // Plugin désactivé ou serveur injoignable : pas de bouton, nouvel essai au prochain chargement.
                }
                if (access.allowed) syncWithHistory();
            }
        }
        if (access.allowed && !document.documentElement.classList.contains('layout-tv')) placeButtons();
        syncNative();
        syncHome();
    }

    keepSignIn();
    const script = document.getElementById('mangarr-client');
    document.head.append(el('link', { rel: 'stylesheet', href: script.src.replace('client.js', 'client.css') }));
    window.addEventListener('popstate', syncWithHistory);
    window.addEventListener('hashchange', syncWithHistory);
    document.addEventListener('input', event => { if (event.target.id === 'searchTextInput') syncNative(); });
    // KefinTweaks met à jour ses boutons pendant le clic : on lit leur état juste après.
    document.addEventListener('click', event => { if (event.target.closest?.('.smart-search-btn')) setTimeout(syncNative); });

    let scheduled = false;
    new MutationObserver(() => {
        if (scheduled) return;
        scheduled = true;
        setTimeout(() => { scheduled = false; refresh(); }, 300);
    }).observe(document.body, { childList: true, subtree: true });
    refresh();
})();
