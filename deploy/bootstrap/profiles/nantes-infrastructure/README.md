# Nantes infrastructure

Select `ollama` or `foundry` in the Bootstrap request `variant` field when planning `nantes-infrastructure` for a Workspace. Each choice supplies the same Workspace Model Profiles, `nantes-tool-chat` and `nantes-json-classifier`. Business profiles can use those names in the target Workspace and borrow the Instance Runtime Profile `maf-builtin` through an authorized reference to `/instance`.

Authorize the Workspace to use the chosen Instance Model Provider, `bootstrap-ollama` or `foundry`. Use a discovered model that supports Tools for chat and structured JSON output for classification.

- For Ollama, `Agentstration:Bootstrap:Parameters:NantesOllamaModel` selects the model and defaults to `qwen3:1.7b`.
- For Foundry, apply the Instance `foundry` profile version `2.0.0` and configure `Agentstration:Bootstrap:Parameters:NantesFoundryChatModel` and `Agentstration:Bootstrap:Parameters:NantesFoundryClassificationModel` with the discovered deployment names.
