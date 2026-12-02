import test from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import vm from "node:vm";
import { JSDOM, VirtualConsole } from "jsdom";

const source = await readFile(resolve(import.meta.dirname, "../src/snapshot-protocol.js"), "utf8");
const origin = "https://example.test";
const tick = () => new Promise((resolve) => setTimeout(resolve, 0));

async function settledDocument(window) {
  if (window.document.readyState !== "complete") {
    await new Promise((resolve) => window.addEventListener("load", resolve, { once: true }));
  }
  await tick();
}

function instrumentedDom(html, url, rootVersion = "1", forceOrigin = false) {
  const fetches = [];
  const errors = [];
  const virtualConsole = new VirtualConsole();
  virtualConsole.on("jsdomError", (error) => errors.push(error.message));
  const dom = new JSDOM(html, {
    url,
    runScripts: "dangerously",
    virtualConsole,
    beforeParse(window) {
      window.fetch = async (url, options) => {
        fetches.push({ url, options });
        return {
          ok: true,
          text: async () => `<script id="snapshot-protocol" data-site-version="${rootVersion}" data-force-origin="${forceOrigin}"></script>`
        };
      };
    }
  });
  return { dom, fetches, errors };
}

async function capture({ position = "head", staleReadiness = false, lateRootReadiness = false, route = "/target" } = {}) {
  const script = `<script id="snapshot-protocol" data-site-version="1">${source}</script>`;
  const html = `<!doctype html><html><head><meta charset="utf-8">${position === "head" ? script : ""}</head><body>
    <div id="app"><main>Home</main><snapshot-ready><title>Home</title><link rel="canonical" href="${origin}/"></snapshot-ready></div>
    ${position === "body" ? script : ""}</body></html>`;
  const { dom } = instrumentedDom(html, `${origin}/?snapshot-protocol=executor`);
  const window = dom.window;
  try {
    await settledDocument(window);
    window.addEventListener("popstate", () => {
      const app = window.document.getElementById("app");
      if (lateRootReadiness) {
        window.setTimeout(() => {
          app.innerHTML = '<main>Home</main><snapshot-ready data-snapshot-route="/"><title>Late home</title></snapshot-ready>';
        }, 0);
        return;
      }
      const stale = staleReadiness ? app.querySelector("snapshot-ready").outerHTML : "";
      app.innerHTML = `${stale}<main>Target</main><snapshot-ready><title>Target</title><link rel="canonical" href="${origin}${route}"><meta name="description" content="Current route"></snapshot-ready>`;
    });
    return await new Promise((resolve, reject) => {
      const timeout = setTimeout(() => reject(new Error("The executor did not answer.")), 2_000);
      window.addEventListener("message", (event) => {
        if (event.data.type !== "snapshot:result" && event.data.type !== "snapshot:error") return;
        clearTimeout(timeout);
        resolve(event.data);
      });
      window.dispatchEvent(new window.MessageEvent("message", {
        source: window,
        origin,
        data: { type: "snapshot:navigate", sessionToken: "executor", requestId: "route-1", targetPath: route, timeoutMs: 500 }
      }));
    });
  } finally {
    window.close();
  }
}

test("generated synchronous head clients validate version metadata parsed after the script", async () => {
  const result = await capture();
  assert.equal(result.type, "snapshot:result");
  assert.ok(result.html.indexOf('id="snapshot-protocol"') < result.html.indexOf('name="snapshot:site-version"'));
  const { dom, fetches, errors } = instrumentedDom(result.html, `${origin}/target/`, "2");
  try {
    await settledDocument(dom.window);
    assert.equal(fetches.length, 1);
    assert.equal(fetches[0].url, "/index.html");
    assert.equal(fetches[0].options.cache, "no-store");
    assert.equal(errors.filter((message) => message.includes("navigation")).length, 1);
  } finally {
    dom.window.close();
  }
});

test("head clients honor a root force-origin directive even when the version is unchanged", async () => {
  const result = await capture();
  const { dom, fetches, errors } = instrumentedDom(result.html, `${origin}/target/`, "1", true);
  try {
    await settledDocument(dom.window);
    assert.equal(fetches.length, 1);
    assert.equal(errors.filter((message) => message.includes("navigation")).length, 1);
  } finally {
    dom.window.close();
  }
});

test("fresh readiness supplies metadata and all readiness wrappers are removed", async () => {
  const result = await capture({ staleReadiness: true });
  assert.equal(result.type, "snapshot:result");
  assert.equal(result.capturedPath, "/target");
  const dom = new JSDOM(result.html);
  try {
    assert.equal(dom.window.document.title, "Target");
    assert.equal(dom.window.document.querySelector('link[rel="canonical"]').href, `${origin}/target`);
    assert.equal(dom.window.document.querySelector('meta[name="description"]').content, "Current route");
    assert.equal(dom.window.document.querySelector("main").textContent, "Target");
    assert.equal(dom.window.document.querySelectorAll("snapshot-ready").length, 0);
  } finally {
    dom.window.close();
  }
});

test("readiness emitted for the previous route after navigation does not satisfy the request", async () => {
  const result = await capture({ route: "/never-ready", lateRootReadiness: true });
  assert.equal(result.type, "snapshot:error");
  assert.equal(result.code, "READY_TIMEOUT");
  assert.equal(result.capturedPath, "/never-ready");
});

test("the initial root capture removes the executor activation query", async () => {
  const result = await capture({ route: "/" });
  assert.equal(result.type, "snapshot:result");
  assert.equal(result.capturedPath, "/");
  const dom = new JSDOM(result.html);
  try {
    assert.equal(dom.window.document.querySelector('meta[name="snapshot:route"]').content, "/");
    assert.equal(dom.window.document.getElementById("snapshot-protocol").getAttribute("data-snapshot-route"), "/");
  } finally {
    dom.window.close();
  }
});

test("canonical restoration retains visitor query parameters and fragments", async () => {
  const result = await capture();
  const { dom, errors } = instrumentedDom(result.html, `${origin}/target/?filter=active&utm_source=test#section`);
  try {
    await settledDocument(dom.window);
    assert.equal(dom.window.location.href, `${origin}/target?filter=active&utm_source=test#section`);
    assert.deepEqual(errors, []);
  } finally {
    dom.window.close();
  }
});

// jsdom intentionally does not implement navigation. Run the unchanged client against
// its real DOM and history with a small location boundary so the requested redirect
// URL can be inspected, including query/fragment data in both directions.
async function runVisitor(html, url, rootVersion = "2") {
  const dom = new JSDOM(html, { url });
  const redirects = [];
  const location = {};
  for (const field of ["href", "origin", "pathname", "search", "hash"]) {
    Object.defineProperty(location, field, { get: () => dom.window.location[field] });
  }
  location.replace = (target) => redirects.push(target);
  const window = {
    location,
    history: dom.window.history,
    addEventListener: dom.window.addEventListener.bind(dom.window),
    dispatchEvent: dom.window.dispatchEvent.bind(dom.window)
  };
  vm.runInNewContext(source, {
    window,
    document: dom.window.document,
    DOMParser: dom.window.DOMParser,
    PopStateEvent: dom.window.PopStateEvent,
    URL,
    AbortController,
    setTimeout,
    clearTimeout,
    queueMicrotask,
    console,
    fetch: async () => ({ ok: true, text: async () => `<script id="snapshot-protocol" data-site-version="${rootVersion}"></script>` })
  });
  await settledDocument(dom.window);
  return { dom, redirects };
}

test("version recovery round-trips a visitor query and fragment through the original loader", async () => {
  const result = await capture();
  const runtime = await runVisitor(result.html, `${origin}/target/?filter=a%2Bb&utm_source=test#section`);
  try {
    assert.equal(runtime.redirects.length, 1);
    const redirect = new URL(runtime.redirects[0], origin);
    assert.equal(redirect.pathname, "/");
    assert.equal(redirect.searchParams.get("snapshot-route"), "/target?filter=a%2Bb&utm_source=test#section");

    const loader = await runVisitor('<script id="snapshot-protocol" data-site-version="2"></script>', redirect.href);
    try {
      assert.equal(loader.dom.window.location.href, `${origin}/target?filter=a%2Bb&utm_source=test#section`);
      assert.equal(loader.redirects.length, 0);
    } finally {
      loader.dom.window.close();
    }
  } finally {
    runtime.dom.window.close();
  }
});

test("version recovery without route metadata appends the visitor query exactly once", async () => {
  const html = '<script id="snapshot-protocol" data-site-version="1"></script><meta name="snapshot:site-version" content="1">';
  const runtime = await runVisitor(html, `${origin}/legacy/?filter=active&utm_source=test#section`);
  try {
    assert.equal(runtime.redirects.length, 1);
    const redirect = new URL(runtime.redirects[0], origin);
    assert.equal(redirect.searchParams.get("snapshot-route"), "/legacy/?filter=active&utm_source=test#section");
  } finally {
    runtime.dom.window.close();
  }
});

for (const [route, logical] of [
  ["/special%20offer", "/special offer"],
  ["/a%23b%3Fc%25d", "/a#b?c%d"],
  ["/%E6%97%A5%E6%9C%AC", "/日本"],
  ["/literal%252F", "/literal%2F"]
]) {
  test(`executor and visitor retain the URL boundary for ${route}`, async () => {
    const result = await capture({ route });
    assert.equal(result.type, "snapshot:result");
    assert.equal(result.capturedPath, logical);
    const runtime = instrumentedDom(result.html, `${origin}${route}/?q=value#fragment`);
    try {
      await settledDocument(runtime.dom.window);
      assert.equal(runtime.dom.window.location.pathname, route);
      assert.equal(runtime.dom.window.location.search, "?q=value");
      assert.equal(runtime.dom.window.location.hash, "#fragment");
      assert.equal(runtime.dom.window.document.querySelector('meta[name="snapshot:route"]').content, route);
      assert.equal(runtime.dom.window.document.getElementById("snapshot-protocol").getAttribute("data-snapshot-route"), route);
      assert.deepEqual(runtime.errors, []);
    } finally {
      runtime.dom.window.close();
    }
  });
}

for (const route of ["/bad%2Fpart", "/bad%5Cpart", "/bad%", "/bad%00part", "/target?q=value", "https://other.test/target"]) {
  test(`executor rejects invalid route URL ${route}`, async () => {
    const result = await capture({ route });
    assert.equal(result.type, "snapshot:error");
    assert.equal(result.code, "INVALID_ROUTE");
  });
}
