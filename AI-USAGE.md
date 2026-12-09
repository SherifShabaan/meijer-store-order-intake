# AI usage

AI assistance covered the implementation, test runner, and documentation.

## Key prompts and context

- The initial request was to create the project from the recruiting email and four attachments.
- The assessment brief asked for a C# .NET 10 order intake worker, a read API, tests, a replay table, design notes, and AI artifacts. It asked for deterministic evaluation from `sentAt` and documented assumptions for gaps in the OMS contract.
- The two JSON files defined the expected input shapes and replay scenarios. Repository and submission prose were produced from those files and the assessment brief.

## Correction and verification

The initial implementation let the JSON deserializer interpret an offset-less timestamp in the host timezone. The malformed-message test reproduced an acceptance for that input. Intake now requires an explicit offset or UTC suffix before making a decision, and the same test covers the fix.

Verification used the .NET 10 SDK, the checked-in test runner, a local HTTP smoke test, and a replay of the sample journal across a host restart.
