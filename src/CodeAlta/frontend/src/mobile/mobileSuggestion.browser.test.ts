import assert from "node:assert/strict";
import test from "node:test";
import { browserExecutable } from "../browserTarget";
import type { Live } from "./contract";
import { fixtureMachines, remoteSession, session } from "./fixtureServer";
import { openPhone } from "./phoneBrowser";
import { testLimit } from "../testTime";

// Where the pictures of this test go, when a person wants to look at them.
const shots = process.env.CODEALTA_SHOTS ?? "";
const long = "run the whole test suite of the parser again, fix what fails, then commit the change on a branch named for the fix";

test("the phone offers the suggested next prompt as a chip that fills the box, never sends, and goes while typing or working", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const phone = await openPhone(server => {
    server.state.sessions = [session("s1", "Fix the parser", "p1", 1, { line: "The parser is fixed.", suggestion: long })];
  }, shots);
  const { server, evaluate, waitFor, click } = phone;
  const push = (live: Partial<Live>) => server.push({ ...server.state.sessions[0]!.live!, at: new Date().toISOString(), ...live });
  const chipShown = '!document.getElementById("suggestion").hidden';
  const type = (text: string) => evaluate(`(() => { const box = document.getElementById("prompt"); box.value = ${JSON.stringify(text)}; box.dispatchEvent(new Event("input", { bubbles: true })); })()`);
  const prompts = () => server.requests.filter(request => request.method === "POST" && request.path.endsWith("/prompt"));
  try {
    await phone.signIn();
    await click('.row[data-id="s1"] .card-link');
    await waitFor(chipShown, "the chip of the suggestion");

    // One line over the box, cut to the width of the phone; the whole text is in its label.
    assert.equal(await evaluate('document.getElementById("suggestion").textContent'), `↳${long}`);
    assert.equal(await evaluate('document.getElementById("suggestion").getAttribute("aria-label")'), `Use suggestion: ${long}`);
    assert.equal(await evaluate('document.getElementById("suggestion").nextElementSibling.id'), "prompt", "just above the box");
    assert.equal(await evaluate('(() => { const text = document.getElementById("suggestion-text"); return text.scrollWidth > text.clientWidth && getComputedStyle(text).textOverflow === "ellipsis"; })()'), true, "a long one is cut with an ellipsis");
    assert.equal(await evaluate("document.documentElement.scrollWidth <= innerWidth"), true, "no horizontal overflow");
    assert.equal(await evaluate('document.getElementById("prompt").placeholder'), "Ask for more…", "the placeholder stays the composer's own");
    await phone.shot("01-suggestion.png");

    // The phone's display preference is local and can be changed without a new turn.
    await click("#pick-more");
    await click("#session-show-suggestions");
    await click("#session-more-done");
    assert.equal(await evaluate(chipShown), false);
    assert.equal(await evaluate("localStorage.getItem('alta.showPromptSuggestions')"), "0");
    await click("#pick-more");
    await click("#session-show-suggestions");
    await click("#session-more-done");
    await waitFor(chipShown, "showing the offer again on this device");

    // A tap fills the box, to edit and send, and sends nothing.
    await click("#suggestion");
    assert.equal(await evaluate('document.getElementById("prompt").value'), long);
    assert.equal(await evaluate('document.activeElement.id'), "prompt");
    assert.equal(await evaluate('document.getElementById("prompt").selectionStart'), long.length, "the cursor at its end");
    assert.equal(await evaluate(chipShown), false, "the box holds text: no chip");
    assert.equal(prompts().length, 0, "nothing sent");

    // Typing hides it; an empty box brings it back.
    await type("");
    await waitFor(chipShown, "back once the box is empty");
    await type("something else");
    assert.equal(await evaluate(chipShown), false);
    await type("");
    await waitFor(chipShown, "back once the box is empty again");

    // A soft keyboard can report Space only through beforeinput.
    const space = (inputType: string, composing: boolean, data = " ") => evaluate(`document.getElementById("prompt").dispatchEvent(
      new InputEvent("beforeinput", { bubbles: true, cancelable: true, inputType: ${JSON.stringify(inputType)}, data: ${JSON.stringify(data)}, isComposing: ${composing} }))`);
    assert.equal(await space("insertFromPaste", false), true);
    assert.equal(await space("insertText", true), true);
    assert.equal(await space("insertText", false), false);
    assert.equal(await evaluate('document.getElementById("prompt").value'), long);
    assert.equal(prompts().length, 0);
    assert.equal(await space("insertText", false), true, "Space is ordinary input once editing");
    await type("");
    await waitFor(chipShown, "back after clearing the accepted suggestion");
    assert.equal(await space("insertText", true, "\u3000"), true, "never consume an IME composition");
    assert.equal(await space("insertText", false, "\u3000"), false, "a single ideographic space also accepts");
    assert.equal(await evaluate('document.getElementById("prompt").value'), long);
    assert.equal(prompts().length, 0);
    await type("");
    await waitFor(chipShown, "back after clearing the suggestion");

    // A settings change on the computer withdraws an idle chip without a new turn or a reconnect.
    const active = server.state.sessions[0]!;
    server.state.sessions[0] = { ...active, live: { ...active.live!, suggestion: null } };
    server.ping();
    await waitFor(`!(${chipShown})`, "an idle chip withdrawn on the computer");
    push({ suggestion: long });
    await waitFor(chipShown, "a fresh live suggestion");

    // A turn that runs hides it; the next turn brings its own.
    push({ live: "running", kind: "writing", line: "Writing…", suggestion: null });
    await waitFor(`!(${chipShown})`, "hidden while a turn runs");
    push({ live: "idle", kind: "assistant", line: "Done.", suggestion: "go ahead", suggestionRunId: "first" });
    await waitFor(`${chipShown} && document.getElementById("suggestion-text").textContent === "go ahead"`, "the next suggestion");

    // Once a prompt is sent after it, it is not offered again before the session says that its next turn started.
    await click("#suggestion");
    await click("#send");
    await waitFor(`!document.getElementById("composer").classList.contains("sending")`, "the prompt sent");
    assert.equal(prompts().length, 1);
    assert.equal(await evaluate(chipShown), false, "the suggestion was answered");
    push({ live: "idle", kind: "assistant", line: "Done.", suggestion: "go ahead", suggestionRunId: "first" });
    await new Promise(resolve => setTimeout(resolve, 300));
    assert.equal(await evaluate(chipShown), false, "still answered");
    push({ live: "idle", kind: "assistant", line: "Done.", suggestion: "go ahead", suggestionRunId: "next" });
    await waitFor(chipShown, "a later turn can offer the same words");
    assert.deepEqual(phone.failures, [], "no error, no policy violation");
  } finally {
    await phone.close();
  }
});

test("the paired phone drops withdrawn offers on list refresh and recovers a missed idle display", { skip: !browserExecutable, timeout: testLimit(90_000) }, async () => {
  const phone = await openPhone(server => {
    server.state.machines = fixtureMachines();
    server.state.sessions = [remoteSession("m2", "s1", "Paired session", "p1", 1, { suggestion: "Run tests", suggestionRunId: "first" })];
  }, shots);
  const { server, evaluate, waitFor, click } = phone;
  const shown = '!document.getElementById("suggestion").hidden';
  const space = () => evaluate('document.getElementById("prompt").dispatchEvent(new InputEvent("beforeinput", { bubbles: true, cancelable: true, inputType: "insertText", data: " " }))');
  try {
    await phone.signIn();
    await click('.row[data-id="@m2/s1"] .card-link');
    await waitFor(shown, "the paired suggestion");
    const target = server.state.sessions[0]!, initial = target.live!;
    const withdrawn = { ...initial, suggestion: null, suggestionRunId: null };
    // Disabling suggestions clears the offer on list cards. An unrelated session causes a list read.
    server.state.sessions[0] = { ...target, live: withdrawn };
    const other = session("other", "New work", "p1", 0, { live: "running" });
    server.state.sessions.push(other);
    server.push(other.live!);
    await waitFor(`!(${shown})`, "a list can withdraw the open session's offer");
    await evaluate('document.getElementById("suggestion").click()');
    assert.equal(await space(), true, "Space is ordinary input after withdrawal");
    assert.equal(await evaluate('document.getElementById("prompt").value'), "");

    // Hold the first idle status until a newer running display reaches the phone.
    server.push({ ...withdrawn, live: "running", canSteer: true });
    await waitFor('document.getElementById("composer").dataset.submit === "steer"', "the new turn is running");
    await evaluate(`(() => {
      const request = window.fetch;
      window.fetch = async (...args) => {
        const reply = await request(...args);
        if (args[0] === "/api/machines/m2/sessions/s1") {
          window.fetch = request;
          const text = await reply.text();
          reply.text = () => new Promise(resolve => { window.releaseStatus = () => resolve(text); });
        }
        return reply;
      };
    })()`);
    server.state.sessions[0] = { ...target, live: initial };
    server.ping();
    await waitFor("!!window.releaseStatus", "an idle reply in flight");
    server.push({ ...withdrawn, live: "running", canSteer: false });
    await waitFor('document.getElementById("composer").dataset.submit === "queue"', "the newer running display");
    await evaluate("window.releaseStatus(); new Promise(resolve => setTimeout(resolve, 0))");
    assert.equal(await evaluate(shown), false, "the older idle status cannot show a chip");
    assert.equal(await evaluate('document.getElementById("abort").hidden'), false);

    // The paired display stops after reporting running. A fresh status read must repair the composer.
    server.state.sessions[0] = { ...target, live: { ...initial, suggestion: "Review changes", suggestionRunId: "second" } };
    server.ping();
    await waitFor(`${shown} && document.getElementById("abort").hidden`, "the heartbeat restored the idle state");
    assert.equal(await space(), false);
    assert.equal(await evaluate('document.getElementById("prompt").value'), "Review changes");
    assert.equal(server.requests.some(request => request.method === "POST" && request.path.endsWith("/prompt")), false);
    assert.deepEqual(phone.failures, []);
  } finally {
    await phone.close();
  }
});
