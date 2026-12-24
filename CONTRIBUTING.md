# Contributing

Keep each pull request focused on one problem. Explain why the change works and give reviewers a way to verify it.

## Before you start

Search the code, issues, and open or merged pull requests for the same behavior. If someone is already working on it, help reproduce the problem, test their branch, or share a missing case.

- **Small fixes and documentation** can go straight to a pull request. Link an existing issue when there is one.
- **New features, breaking changes, and substantial redesigns** are worth discussing first. Describe the use case, what you tried, and the trade-offs. Give maintainers a chance to agree on the direction before you invest in the implementation.
- **Bug reports** should include the affected version, the smallest steps that reproduce the problem, and the expected and actual results. Include the platform or configuration when it matters.
- **Suspected vulnerabilities** belong in the project's private security reporting channel. Check the security policy or contact a maintainer privately before sharing details.

## Make one coherent change

Fork the repository if you need a place to push. Start a new branch from the latest default branch unless the project specifies another target.

Keep everything needed to solve one problem together, including tests, documentation, and changes to affected callers. Split out unrelated fixes, formatting, and refactors. If a reviewer could accept one change and reject the other, consider separate pull requests.

- Follow the surrounding code and the repository's formatting and build settings.
- Reuse existing helpers where they fit. Explain any new dependency or abstraction that adds maintenance work.
- Check how existing callers, saved data, configuration, and supported platforms behave after the change. Document any required migration.
- Update examples, configuration references, and user documentation when the behavior they describe changes. Regenerate derived files using the project's tools.
- Keep commits focused and give each a message that explains the change. Inspect the full diff against the target branch before requesting review.

You are responsible for everything you submit, including generated or AI-assisted work. Review it, verify it, and be ready to explain the choices in your own words. Follow any project-specific rules on automation, attribution, and disclosure.

## Verify the result

Check the README, local development instructions, and CI configuration for the commands that apply to the area you changed. Start with the smallest check that demonstrates the behavior. Run the applicable build, formatting, lint, and test commands. Widen the checks when a shared component changes.

| Change | What to show in the pull request |
| --- | --- |
| Bug fix | How to reproduce the failure and the result before and after the fix. Add a regression test when practical. |
| Feature or API | A usage example, the expected outcome, and a relevant edge case or failure path. |
| Refactor | The checks that show existing behavior is preserved for affected callers. |
| User interface | Before and after screenshots, or a short recording for interactions and timing. |
| Performance | Comparable measurements using the same workload and environment. Include the command and any trade-offs. |
| Documentation or configuration | Check the rendered result, links, examples, or configuration with the relevant tool. |

Use existing tests when they cover the behavior. Add or update coverage where it is missing. If automation is impractical, provide reproducible manual steps. Report what you actually ran, what you observed, and what remains unverified. Explain any skipped or failing checks.

## Open the pull request

Choose a short title that names the affected behavior. Follow the project's title convention when it has one.

Use the pull request template when available. Keep the description understandable without opening the linked issue or reading the diff.

1. **Problem.** Explain who is affected and what goes wrong. Link relevant context. Use `Fixes #123` when the change fully resolves the issue, or `Related to #123` for partial work.
2. **Change.** Explain why the approach works. Call out meaningful alternatives, compatibility risks, or required actions when relevant.
3. **Verification.** Give a reviewer enough detail to repeat your checks and compare results. Link long logs or recordings. Remove secrets and personal data from code, fixtures, logs, and screenshots.

For a small change, a sentence or two per section is enough. If you want early feedback, open a draft and say which decision needs review.

### Example pull request

> **fix(config): preserve explicit false values when loading defaults**
>
> **Problem**
>
> A user who sets `autoUpdate` to `false` still gets automatic updates after restarting the app.
>
> **Change**
>
> The loader now applies the default only when the key is missing. Previously, it treated an explicit `false` as missing.
>
> **Verification**
>
> I restarted the app with `autoUpdate` set to `false`. Before the fix, the setting switched back on. After the fix, it stayed off. I also removed the key and confirmed that updates still default to on.

## During review

Watch the CI checks and respond to feedback on the same pull request. Fix failures caused by your change. If a failure looks unrelated, share the evidence. Resolve conflicts and repeat the affected checks after revisions.

Keep the description and test results current. Summarize significant updates when requesting another review. If you disagree with feedback, explain the trade-off and suggest a way to test it.
