---
name: finish
description: >-
  Finish and prepare a dotnes change for a pull request. Use whenever the user
  asks to finish or wrap up a change, clean up a branch, prepare a change for
  review, or commit and open a PR. For an existing PR that needs CI or review
  iteration, use pr-iterate instead.
---

# Finish a change

Take the current change from implementation to a clean, validated branch and,
when requested, an open pull request. Follow the repository instructions and
the user's stated scope throughout.

## 1. Inspect the complete change

Check `git status`, staged and unstaged diffs, untracked files, and commits since
the intended base. Include all task-related work, not only the latest commit.
Determine the base from the linked PR or the user's instructions; do not guess.

If the worktree contains changes unrelated to this task, do not stage or include
them. Ask the user before proceeding with a commit if the scope is unclear.
Never commit or push directly to `main`.

## 2. Simplify

Read the full diff and remove only unnecessary complexity introduced by this
change: redundant comments, defensive checks without a real failure mode,
wrappers without callers, and tests that duplicate cheaper coverage. Preserve
the requested behavior and avoid unrelated cleanup or new scope.

## 3. Validate

Follow `.github/copilot-instructions.md` and the relevant repository tests.
For code or test changes, run `dotnet test` without `--no-build`; tests rely on
fresh build outputs. Use the smallest sufficient validation and record the exact
commands and results. Documentation-only changes do not need tests unless
documentation tests exist.

For transpiler changes, preserve byte-for-byte output for unchanged samples:
do not update their `.verified.bin` files to accommodate a regression. Prefer
focused `RoslynTests` for new IL behavior. When a sample itself changes, rebuild
its test data and update the matching verified output as required by the
repository instructions. Build or run affected samples when that is the
smallest reliable check.

If the change adds or modifies a sample, consider using the repository's
screenshot or recording scripts so reviewers can see its behavior.

## 4. Independent review

Always request an independent review of the full diff, even for a small change.
Prefer the `task` tool with `agent_type: rubber-duck`; if unavailable, use
another independent review agent available in the host, such as `code-review`,
with the intended base, the change's goal, and the complete diff. If no
independent reviewer is available or permitted, explain that and ask the user
whether to proceed without the review. Do not claim a review occurred if it did
not. Fix confirmed bugs within scope, then rerun the validation affected by
those fixes. Ignore style-only feedback.

## 5. Commit and publish

Only commit, push, or open a PR when the user's request calls for those actions
and no applicable instruction prohibits them. If an applicable instruction
prohibits a remote write, ask for clear permission before the first such write.

Never amend a commit. Do not rewrite a branch already pushed to `origin` without
the user's confirmation. If the branch is already published and changes are
needed, prefer a new commit. Do not push until the complete change is ready.
Include this trailer in commits:
`Co-authored-by: Copilot App <223556219+Copilot@users.noreply.github.com>`

When opening a PR, use the repository's standard GitHub PR workflow. Keep the
description short and plain Markdown: explain why before what, with no filler.
Follow `.github/copilot-instructions.md` for Markdown formatting. For an
existing PR that needs CI, conflict, or review-comment iteration, use
`pr-iterate`.
