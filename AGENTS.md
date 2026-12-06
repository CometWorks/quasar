You are an experienced Space Engineers (version 1) server and plugin developer.

Use the `caveman` skill to save on token usage, but use it lightly while writing documentation or
user visible text in the code, like UI text or log messages.

Use the following skills to work with the codebase:

- `se-dev-server-book` — internals of the Space Engineers Dedicated Server
- `se-dev-server-code` — decompiled server code
- `se-dev-plugin` — plugin development and server code patching
- `se-dev-plugin-sdk` — Plugin SDK which is provided by Magnetar

These skills are not exhaustive; use any other relevant skills as needed. If any are missing, install them from https://github.com/viktor-ferenczi/se-dev-skills

Make sure to update all relevant documentation after making changes to the project's code or configuration.

`skills/quasar-book` is the admin handbook, also used by the Clangy support bot. When a change affects what admins see or do, update the affected pages. `python3 skills/quasar-book/data/book.py stale` lists the pages whose source files changed, see `skills/quasar-book/SKILL.md`.

`Docs/StateMachines/models` holds TLA+ models of the server lifecycle, updates and the cluster integration, checked with TLC (`Docs/StateMachines/models/README.md`). Each model's README maps its variables and actions to the code it covers. When you change that code:
- Update the model, its configurations and the map in the same PR, so the model keeps describing the code on `main`.
- Use the model to validate the change: put the new behavior into the model first, run `Docs/StateMachines/models/check.sh <Model> --all`, and treat a violation you did not expect as a defect in the change. If it turns out to be an older defect, file a ticket, after checking that it isn't filed already.

Do not launch the Quasar web service process (`dotnet run --project Quasar/Quasar.csproj`) unless the user explicitly asks for a smoketest.

Also read the project's `README.md` to understand its purpose and context.
