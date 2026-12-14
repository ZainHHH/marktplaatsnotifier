// Shows data/deals.json, which the bot writes on every run. No accounts and no tracking:
// saved finds and the time of your last visit stay in your own browser.

const KINDS = {
  gpu: "Graphics cards", pc: "Gaming PCs", cpu: "Processors", ram: "Memory", mb: "Motherboards", ssd: "SSDs",
  monitor: "Monitors", console: "Consoles", controller: "Controllers", laptop: "Laptops", other: "Other parts",
};
const $ = (id) => document.getElementById(id);
const euro = (n) => "€" + Math.round(n).toLocaleString("nl-NL");

// Private windows can refuse storage; the page works without it.
const store = {
  get(key, fallback) { try { return JSON.parse(localStorage.getItem(key)) ?? fallback; } catch { return fallback; } },
  set(key, value) { try { localStorage.setItem(key, JSON.stringify(value)); } catch { /* not remembered */ } },
};

let deals = [];
let kind = "";
const saved = new Set(store.get("saved", []));
const lastVisit = store.get("lastVisit", 0);

// Bid listings: what you'd have to beat is the asking price or the highest bid.
const priceNow = (d) => (d.bids ? Math.max(d.price, d.highestBid) : d.price);
const euros = (d) => (d.typical > 0 ? d.typical - priceNow(d) : 0);
const percent = (d) => (d.typical > 0 ? (1 - priceNow(d) / d.typical) * 100 : 0);

const SORTS = {
  new: (a, b) => new Date(b.found) - new Date(a.found),
  percent: (a, b) => percent(b) - percent(a),
  euros: (a, b) => euros(b) - euros(a),
  cheap: (a, b) => priceNow(a) - priceNow(b),
};

function ago(date) {
  const minutes = Math.max(0, Math.round((Date.now() - new Date(date)) / 60000));
  if (minutes < 2) return "just now";
  if (minutes < 60) return `${minutes} min ago`;
  const hours = Math.round(minutes / 60);
  if (hours < 24) return `${hours} h ago`;
  const days = Math.round(hours / 24);
  return days === 1 ? "yesterday" : `${days} days ago`;
}

// Links and photos come from the listings, so only real web addresses are used.
const safeUrl = (url, host) => {
  try {
    const u = new URL(url);
    return u.protocol === "https:" && (u.hostname === host || u.hostname.endsWith("." + host) || host === "") ? u.href : "";
  } catch { return ""; }
};

function matches(d, withKind = true) {
  if (withKind && kind && d.kind !== kind) return false;
  if ($("ships").checked && !d.ships) return false;
  if ($("fixed").checked && d.bids) return false;
  if ($("saved").checked && !saved.has(d.id)) return false;
  const max = Number($("max").value);
  if (max > 0 && priceNow(d) > max) return false;
  const text = `${d.product} ${d.title} ${d.city}`.toLowerCase();
  return $("search").value.toLowerCase().split(/\s+/).every((word) => text.includes(word));
}

function card(d) {
  const li = $("deal").content.firstElementChild.cloneNode(true);
  const q = (s) => li.querySelector(s);
  const url = safeUrl(d.url, "marktplaats.nl");
  const name = d.product.replace(/ \(all\)$/, "") || d.title;

  q(".photo").href = url;
  const photo = safeUrl(d.photo, "");
  if (photo) { q("img").src = photo; q("img").onerror = (e) => e.target.remove(); } else { q("img").remove(); }

  const tag = (text, style = "") => {
    const span = document.createElement("span");
    span.textContent = text;
    span.className = style;
    q(".tags").append(span);
  };
  if (lastVisit && new Date(d.found) > lastVisit) tag("New", "fresh");
  if (d.grade === "STEAL") tag("Half price or less", "hot");
  else if (d.grade === "BARGAIN") tag("Bargain", "hot");
  if (d.bids) tag("Open to bids");
  if (d.oldPrice > d.price) tag("Price lowered");

  q("h2 a").href = url;
  q("h2 a").textContent = name;
  if (name.toLowerCase() !== d.title.toLowerCase()) q(".title").textContent = d.title;
  q(".title").title = d.title;
  q(".facts").textContent = [d.city, d.ships ? "can be shipped" : "pickup only", d.condition, `found ${ago(d.found)}`].filter(Boolean).join(", ");
  q(".warn").textContent = d.warnings.join(". ");

  q(".price").textContent = euro(d.price);
  if (d.oldPrice > d.price) {
    const s = document.createElement("s");
    s.textContent = euro(d.oldPrice);
    q(".price").append(s);
  }
  const normal = q(".normal");
  if (d.typical > 0) {
    const under = Math.round(percent(d));
    q(".paid").style.width = Math.max(3, Math.min(100, 100 - under)) + "%";
    q(".ruler").setAttribute("aria-label", `${under}% under the normal price of ${euro(d.typical)}`);
    const b = document.createElement("b");
    b.textContent = `${under}% under`;
    normal.append(b, ` normal ${euro(d.typical)}`);
    if (d.note) normal.title = d.note;
  } else {
    q(".ruler").remove();
    normal.textContent = "Within the laptop budget";
  }
  if (d.bids && d.highestBid > 0) normal.append(document.createElement("br"), `Highest bid ${euro(d.highestBid)}`);

  const button = q(".save");
  const show = () => {
    button.setAttribute("aria-pressed", saved.has(d.id));
    button.textContent = saved.has(d.id) ? "Saved" : "Save";
    button.setAttribute("aria-label", `${button.textContent}: ${name}`);
  };
  button.onclick = () => {
    if (!saved.delete(d.id)) saved.add(d.id);
    store.set("saved", [...saved]);
    show();
    if ($("saved").checked) render();
  };
  show();
  return li;
}

function renderKinds(list) {
  const box = $("kinds");
  const focused = box.contains(document.activeElement) ? document.activeElement.dataset.kind : null;
  box.replaceChildren();
  const present = Object.keys(KINDS).filter((k) => deals.some((d) => d.kind === k));
  for (const k of ["", ...present]) {
    const button = document.createElement("button");
    button.type = "button";
    button.dataset.kind = k;
    button.setAttribute("aria-pressed", kind === k);
    const n = document.createElement("span");
    n.className = "n";
    n.textContent = k ? list.filter((d) => d.kind === k).length : list.length;
    button.append(k ? KINDS[k] : "Everything", n);
    button.onclick = () => { kind = k; render(); };
    box.append(button);
    if (focused === k) button.focus();
  }
}

function render() {
  renderKinds(deals.filter((d) => matches(d, false)));
  const list = deals.filter((d) => matches(d)).sort(SORTS[$("sort").value]);
  $("deals").replaceChildren(...list.map(card));
  $("deals").hidden = list.length === 0;
  $("count").textContent = list.length ? `${list.length} ${list.length === 1 ? "find" : "finds"}` : "";

  const empty = $("empty");
  empty.hidden = list.length > 0;
  if (list.length > 0) return;
  empty.replaceChildren();
  if (deals.length === 0) {
    empty.textContent = "No finds yet. The bot adds them here after its next check.";
    return;
  }
  const button = document.createElement("button");
  button.type = "button";
  button.textContent = "Clear filters";
  button.onclick = () => {
    kind = "";
    $("search").value = $("max").value = "";
    for (const id of ["ships", "fixed", "saved"]) $(id).checked = false;
    render();
  };
  empty.append("Nothing matches these filters.", document.createElement("br"), button);
}

function showStatus(data) {
  const updated = new Date(data.updated);
  const known = updated.getFullYear() > 2000;
  const old = known && Date.now() - updated > 6 * 3600 * 1000;
  const el = $("status");
  el.classList.toggle("problem", data.status === "blocked" || data.status === "error" || old);
  if (data.status === "blocked") el.textContent = `Marktplaats refused the last check${known ? `, so these finds are from ${ago(updated)}` : ""}. Some may be sold.`;
  else if (data.status === "error") el.textContent = `The last check didn't work${known ? `, so these finds are from ${ago(updated)}` : ""}. Some may be sold.`;
  else if (!known) el.textContent = "Waiting for the first check.";
  else el.textContent = `Last checked ${ago(updated)}${old ? ". Some finds may be sold." : ""}`;
}

for (const id of ["search", "max"]) $(id).addEventListener("input", render);
for (const id of ["sort", "ships", "fixed", "saved"]) $(id).addEventListener("change", render);

// Looks for new finds every minute while the page is open.
let shown = "";
async function load() {
  try {
    const response = await fetch("data/deals.json", { cache: "no-cache" });
    if (!response.ok) throw new Error(response.status);
    const text = await response.text();
    const data = JSON.parse(text);
    showStatus(data);
    const list = JSON.stringify(data.deals);
    if (list === shown) return; // nothing new: leave the list alone
    shown = list;
    deals = data.deals;
    render();
    store.set("lastVisit", Date.now());
  } catch {
    $("status").textContent = shown ? "Can't reach the bot right now. Trying again in a minute." : "The finds couldn't be loaded. Trying again in a minute.";
    $("status").classList.add("problem");
  }
}
load();
setInterval(load, 60000);
