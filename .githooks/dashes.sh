#!/bin/sh
# Prints up to five line numbers of standard input holding an em or en dash. The repository's prose and commit
# messages use a period or a comma instead; code and vendored text are not checked. Called by commit-msg and
# pre-commit.
em=$(printf '\342\200\224'); en=$(printf '\342\200\223')
grep -n -F -e "$em" -e "$en" | cut -d: -f1 | head -5 | paste -s -d, -
