import assert from "node:assert/strict";
import test from "node:test";
import { edge, withCanvas } from "../statistics/browserHarness";
import { testLimit } from "../testTime";

const options = { entry: "../pluginProviders/pluginProviderSettings.mount.tsx", fixture: "pluginSettingsFixture", rpcFixture: "../demo-api.ts", width: 1600, height: 1000 } as const;

test("native Codex settings distinguish host approvals and allow clearing a previous sandbox", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until('document.querySelector(\'[data-provider-key="personal"]\')', "the local Codex provider");
    await page.click('[data-provider-key="personal"]');
    await page.clickText(".provider-form-tab", "Advanced");
    await page.until("document.querySelector('#plugin-setting-native_mode')", "the native mode switch");
    assert.equal(await page.evaluate("!!document.querySelector('#plugin-setting-single_model_id')"), false);
    await page.evaluate("document.querySelector('#plugin-setting-native_mode').click()");
    await page.until("document.querySelector('#plugin-setting-models_include_regex')", "the native discovery filters");
    assert.equal(await page.evaluate("document.querySelector('#plugin-setting-codex_home').placeholder"), "~/.codex");
    await page.click("#plugin-setting-single_model_id");
    await page.type("gpt-example");
    await page.click("#plugin-setting-models_include_regex");
    await page.type("^gpt-");
    await page.clickText(".provider-form-tab", "Sessions");
    await page.until("document.querySelector('#provider-sandbox')", "the provider sandbox");
    assert.match(await page.evaluate<string>("document.querySelector('#provider-permission-mode').closest('.bp6-form-group').textContent"), /approvals for CodeAlta tools/);
    assert.deepEqual(await page.evaluate("[...document.querySelector('#provider-sandbox').options].map(option => option.value)"), ["", "off", "workspace"],
      "the existing profile can be cleared, and no new one can be assigned");
    const choose = async (selector: string, value: string) => {
      await page.until(`[...document.querySelectorAll('${selector} option')].some(option => option.value === '${value}')`, selector);
      await page.evaluate(`(() => { const select = document.querySelector('${selector}'); select.value = '${value}'; select.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    };
    await choose("#provider-sandbox", "off");
    await page.until("pluginSettingsFixture.sandbox === 'off' && document.querySelector('#provider-sandbox')?.value === 'off'", "saved provider sandbox");
    await page.click("button.provider-sandbox-add");
    await choose(".provider-sandbox-add select", "gpt-example");
    await page.until("pluginSettingsFixture.modelSandbox === 'off' && document.querySelector('.provider-sandbox-models select')", "model override without a profile");
    assert.deepEqual(await page.evaluate("[...document.querySelector('.provider-sandbox-models select').options].map(option => option.value)"), ["", "off"]);
    await choose("#provider-code-mode", "only");
    await page.until("pluginSettingsFixture.mode === 'only' && document.querySelector('#provider-code-mode')?.value === 'only'", "saved Code Mode");
    await page.clickText(".provider-settings-footer button", "Save and apply");
    await page.until("pluginSettingsFixture.saved.length === 1", "the saved plugin settings");
    assert.equal(await page.evaluate("pluginSettingsFixture.saved[0].expectedRevision"), "revision-3", "immediate changes keep the draft current");
    assert.deepEqual(await page.evaluate("pluginSettingsFixture.saved[0].values"), [
      { key: "native_mode", flag: true }, { key: "codex_home", text: null },
      { key: "single_model_id", text: "gpt-example" }, { key: "models_include_regex", text: "^gpt-" },
    ]);
  }, options);
});

test("the panel of a plugin provider shows once after the form changes around it", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const panels = `document.querySelectorAll('.plugin-provider-panel').length`;
    await page.until(`document.querySelector('.provider-state-problem') && document.querySelector('.plugin-provider-command code')`, "the signed-out provider and its command");
    assert.equal(await page.evaluate(panels), 1);
    // Ready once tested: the problem above the fields goes away, and the panel must not be left behind a second time.
    await page.clickText('.provider-settings-footer button', 'Test selected provider');
    await page.until(`pluginSettingsFixture.probes === 1 && !document.querySelector('.provider-state-problem')`, "the tested provider");
    assert.equal(await page.evaluate(panels), 1);
  }, options);
});

test("the panel of a plugin provider shows what the provider runs after its update", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const command = `document.querySelector('.plugin-provider-command code')?.textContent`;
    await page.until(`${command} === 'copilot --acp'`, "the command before the update");
    await page.click("#provider-name");
    await page.type("My provider");
    await page.clickText('.plugin-provider-command button', 'Update to 1.0.2');
    await page.until(`${command} === 'copilot-1.0.2 --acp'`, "the command of the updated provider");
    assert.equal(await page.evaluate("document.querySelector('#provider-name').value"), "My provider", "a provider update preserves unsaved edits");
    assert.equal(await page.evaluate(`document.querySelectorAll('.plugin-provider-command button').length`), 0, "no update is offered any more");
    assert.match(String(await page.evaluate(`document.querySelector('.plugin-provider-panel').textContent`)), /Updated to 1\.0\.2\./);
  }, options);
});

test("a plugin provider offers Duplicate in the footer", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    await page.until(`!!document.querySelector('.plugin-provider-panel')`, "the plugin provider form");
    await page.clickText('.provider-settings-footer button', 'Duplicate');
    await page.until(`pluginSettingsFixture.duplicated.length === 1`, "duplicateProvider was called");
    assert.deepEqual(await page.evaluate<string[]>(`pluginSettingsFixture.duplicated`), ["copilot"]);
  }, options);
});

test("the panel of a plugin provider has no Account or Command row when its plugin has neither", { skip: !edge, timeout: testLimit(90_000) }, async () => {
  await withCanvas(async page => {
    const rows = `document.querySelectorAll('.plugin-provider-sign-in, .plugin-provider-command').length`;
    await page.until(`!!document.querySelector('.plugin-provider-command code')`, "the provider that signs in and runs a command");
    assert.equal(await page.evaluate(rows), 2);
    await page.click('[data-provider-key="keyonly"]');
    await page.until(`document.querySelector('.plugin-provider-panel') && ${rows} === 0`, "the panel without the two rows");
    assert.doesNotMatch(String(await page.evaluate(`document.querySelector('.plugin-provider-panel').textContent`)), /Sign in/);
  }, options);
});
