# Reviewing

Review every change for least invasiveness, not only for correctness. For each place a change touches, ask:

- **Simpler:** could it do the same with less machinery, such as fewer types, fewer branches or no new state?
- **Reused:** does the codebase already have something that does this, which the change could call or extend?
- **Less:** could the same result come from fewer changed lines, files or public members?

Name the smaller alternative for each finding, and say when the saving isn't worth the change.
