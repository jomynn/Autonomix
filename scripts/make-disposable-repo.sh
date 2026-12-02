#!/bin/sh
# Creates a small throw-away python repository with one failing test, for the first Developer Agent run (decision Q10).
# Usage: scripts/make-disposable-repo.sh <allowed-repositories-root> [name]
set -eu
root="${1:?usage: make-disposable-repo.sh <allowed-repositories-root> [name]}"
name="${2:-calc-demo}"
dir="$root/$name"
[ -e "$dir" ] && { echo "refusing to overwrite existing $dir" >&2; exit 1; }
mkdir -p "$dir/src" "$dir/tests"
: > "$dir/src/__init__.py"; : > "$dir/tests/__init__.py"
cat > "$dir/src/calc.py" <<'PY'
def add(a, b):
    return a - b


def double(a):
    return a * 2
PY
cat > "$dir/tests/test_calc.py" <<'PY'
import unittest

from src.calc import add, double


class CalcTests(unittest.TestCase):
    def test_add(self):
        self.assertEqual(add(2, 3), 5)

    def test_double(self):
        self.assertEqual(double(4), 8)
PY
printf '__pycache__/\n*.pyc\n' > "$dir/.gitignore"
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
git -C "$dir" init -q -b main
git -C "$dir" add -A
git -C "$dir" -c user.name=Disposable -c user.email=disposable@example.invalid -c commit.gpgsign=false commit -q -m "initial: add() has a bug"
echo "$dir"
