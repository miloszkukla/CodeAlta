import { useState } from "react";
import { Button, HTMLSelect, InputGroup, Tag, TagInput } from "@blueprintjs/core";
import type { GlobalConfigPromptSuggestionSettingsResponse, GlobalConfigSavePromptSuggestionSettingsRequest } from "#neoastra";
import { SettingsField as Field } from "./SettingsField";
import { useShellLanguage } from "./shellLanguage";

/** Separate requests stay with the session's provider. Saving one override leaves all other providers alone. */
export function SeparateSuggestionFields({ suggestions, disabled, save }: {
  suggestions: GlobalConfigPromptSuggestionSettingsResponse;
  disabled: boolean;
  save: (change: Partial<Omit<GlobalConfigSavePromptSuggestionSettingsRequest, "expectedEpoch">>) => Promise<boolean>;
}) {
  const { t } = useShellLanguage();
  const [provider, setProvider] = useState("");
  const [model, setModel] = useState("");
  const excluded = suggestions.excludedModels;
  const saveOverride = async () => {
    if (disabled || !provider.trim() || !model.trim()) return;
    if (await save({ providerKey: provider.trim(), providerModel: model.trim() })) {
      setProvider("");
      setModel("");
    }
  };
  return <>
    <Field setting="sessions.prompt_suggestion_effort" label={t("Reasoning effort")} htmlFor="settings-prompt-suggestion-effort"
      notice={<p className="settings-field-help">{t("Applies only to separate suggestions. The provider may charge more for higher effort.")}</p>}>
      <HTMLSelect id="settings-prompt-suggestion-effort" value={suggestions.effort} disabled={disabled}
        onChange={event => void save({ effort: event.currentTarget.value })}>
        <option value="">{t("Provider default")}</option>
        {["none", "minimal", "low", "medium", "high", "xhigh", "max"].map(effort => <option key={effort} value={effort}>{effort}</option>)}
      </HTMLSelect>
    </Field>
    <Field setting="sessions.prompt_suggestion_models" label={t("Provider overrides")} htmlFor="settings-prompt-suggestion-provider"
      notice={<>
        <p className="settings-field-help">{t("Use a different suggestion model for a specific provider. Its key is listed in Providers.")}</p>
        <form className="settings-field-wide suggestion-provider" onSubmit={event => { event.preventDefault(); void saveOverride(); }}>
          <InputGroup id="settings-prompt-suggestion-provider" aria-label={t("Provider key")} placeholder={t("Provider key")} maxLength={64}
            value={provider} disabled={disabled} onChange={event => setProvider(event.currentTarget.value)} />
          <InputGroup id="settings-prompt-suggestion-provider-model" aria-label={t("Model")} placeholder={t("Model")} maxLength={256}
            value={model} disabled={disabled} onChange={event => setModel(event.currentTarget.value)} />
          <Button type="submit" disabled={disabled || !provider.trim() || !model.trim()}>{t("Save")}</Button>
        </form>
      </>}>
      {suggestions.models.map(({ providerKey, model }) => <Tag key={providerKey} minimal
        endIcon={<Button size="small" variant="minimal" icon="cross" disabled={disabled} aria-label={t("Remove {name}", { name: providerKey })}
          onClick={() => void save({ providerKey, providerModel: "" })} />}>{providerKey} → {model}</Tag>)}
    </Field>
    <Field setting="sessions.prompt_suggestion_excluded_models" label={t("Excluded models")} htmlFor="settings-prompt-suggestion-excluded-models"
      notice={<p className="settings-field-help">{t("Skip the extra request if the session model or suggestion model is listed. Press Enter after each model ID.")}</p>}>
      <TagInput inputProps={{ id: "settings-prompt-suggestion-excluded-models", maxLength: 256 }} placeholder={t("Model")}
        values={[...excluded]} disabled={disabled} addOnBlur separator={false} tagProps={{ minimal: true }}
        onAdd={added => { void save({ excludedModels: [...excluded, ...added.map(item => item.trim()).filter(Boolean)] }); }}
        onRemove={(_, index) => void save({ excludedModels: excluded.filter((_, at) => at !== index) })} />
    </Field>
  </>;
}
