# DeskBox code health checks

Run these commands from the repository root with the .NET SDK selected in CI.

```powershell
dotnet run --project scripts/DeskBox.CodeHealth -c Release -- --self-test
dotnet run --project scripts/DeskBox.CodeHealth -c Release --no-build -- HEAD
```

The second command compares the local product sources with the commit you supply. Use the base commit of a branch to include committed changes. Omitting the revision compares with HEAD. CI uses the pull request base or the previous main commit. The report is written to `artifacts/code-health.md` and uploaded as the `code-health` artifact.

| Signal | Response |
| --- | --- |
| A type exceeds 3,500 lines and grows in lines or mutable fields | Review state ownership across all partial declarations. |
| A new or growing method exceeds 200 lines | Review the behavior being added and its tests. |
| A new or growing method exceeds 1,000 lines | The check fails. Extract a coherent operation and verify behavior. |
| A method body of at least 80 tokens gains another identical copy | Review the copies for a common implementation. |
| A private field or method name occurs only once in product C# and XAML | Inspect the report manually. No automatic deletion. |

The comparison uses Roslyn syntax trees for the regular Release branch. It excludes build output through Git's file inventory. The metrics count source spans including comments and blank lines. Nested types have their own entries. The parent span includes their lines. Changes to a type name or method signature can create a new comparison key.

Treat candidate names as review hints. Interop layouts, generators, reflection, test hooks, bindings and other compilation variants may require an otherwise unreferenced declaration. Run the affected tests and channel builds before removing anything. Keep the existing architecture tests for per-file limits, global service access, domain boundaries and settings ownership.
