#!/usr/bin/env python3
"""Prints the counterexample of a TLC log as one line per step plus the variables that step changed.

    Docs/StateMachines/models/trace.py $MODELS_STATE_DIR/QuasarLifecycle/MainRestartDeferred/tlc.log [--hide resps,msgs]

TLC prints every variable of every state; a trace of 15 steps is then a thousand lines.
"""

import re
import sys


def main() -> int:
    if len(sys.argv) < 2:
        print(__doc__, file=sys.stderr)
        return 2
    hidden = set()
    if "--hide" in sys.argv:
        hidden = set(sys.argv[sys.argv.index("--hide") + 1].split(","))
    with open(sys.argv[1], encoding="utf-8") as log:
        text = log.read().split("\nError:", 1)[-1]
    states = re.split(r"\n(?=State \d+:|Back to state)", text)[1:]
    if not states:
        print("no counterexample in this log")
        return 1
    previous: dict[str, str] = {}
    for state in states:
        head, _, body = state.partition("\n")
        action = re.search(r"<(\w+)", head)
        number = re.match(r"State (\d+)", head)
        if not number:
            print(head.strip())
            continue
        body = body.split("\n\n", 1)[0]
        values = {
            match.group(1): " ".join(match.group(2).split())
            for match in re.finditer(r"/\\ (\w+) = (.*?)(?=\n/\\ |\Z)", body, re.S)
        }
        print(
            f"{number.group(1)}. {action.group(1) if action else head.split(':', 1)[1].strip()}"
        )
        if previous:
            for name, value in values.items():
                if name not in hidden and previous.get(name) != value:
                    print(f"      {name} = {value}")
        previous = values
    return 0


if __name__ == "__main__":
    sys.exit(main())
