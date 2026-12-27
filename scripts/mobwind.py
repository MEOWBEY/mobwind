#!/usr/bin/env python3
"""Thin launcher forwarding to the repo-root mobwind.py entrypoint."""

import pathlib
import sys

ROOT = pathlib.Path(__file__).resolve().parent.parent
if str(ROOT) not in sys.path:
    sys.path.insert(0, str(ROOT))

from mobwind_kit.cli import main

if __name__ == "__main__":
    raise SystemExit(main())
