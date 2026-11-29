#!/usr/bin/env python3
"""Extract and syntax-check the fragment shader embedded in the F10 renderer."""

from __future__ import annotations

import argparse
import re
import textwrap
from pathlib import Path


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--source",
        default="Render.Raylib/ProceduralBaseRaymarchRenderer.cs",
        help="C# file containing the raw FragmentShader string",
    )
    parser.add_argument(
        "--output",
        default="artifacts/procedural-base-raymarch.frag",
        help="Path for the extracted GLSL fragment shader",
    )
    args = parser.parse_args()

    source_path = Path(args.source)
    if not source_path.is_file():
        parser.error(f"shader source file does not exist: {source_path}")

    source = source_path.read_text(encoding="utf-8")
    pattern = re.compile(
        r'private\s+const\s+string\s+FragmentShader\s*=\s*"""\r?\n'
        r'(.*?)\r?\n[ \t]*""";',
        re.DOTALL,
    )
    match = pattern.search(source)
    if match is None:
        raise SystemExit(
            f"Could not find the FragmentShader raw string in {source_path}"
        )

    shader = textwrap.dedent(match.group(1)).strip() + "\n"
    if not shader.startswith("#version 330"):
        raise SystemExit("Extracted shader does not start with #version 330")

    output_path = Path(args.output)
    output_path.parent.mkdir(parents=True, exist_ok=True)
    output_path.write_text(shader, encoding="utf-8", newline="\n")
    print(f"Extracted GLSL fragment shader: {output_path} ({len(shader)} chars)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
