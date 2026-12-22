#!/usr/bin/env python3
"""Write the Summary section of the pull request that produced a commit.

The text becomes the notes of the private build receipt, so the other pull request sections (areas,
database, testing, checklist) and the git log stay out of them. The GitHub release does not carry it:
it links to the Resgrid Changelog.

The pull request is the one GitHub links to the commit (GET /repos/{repo}/commits/{sha}/pulls),
preferring the one whose merge commit is the commit itself. When the pull request has no Summary
text the pull request title is used, and when no pull request is found the commit subject is used;
both write a workflow warning. A GitHub API failure falls back the same way rather than failing the
release.

Local check without the API:  python3 pr-summary.py --body-file body.md --output summary.md
"""
import argparse
import http.client
import json
import os
import re
import subprocess
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path

HEADING = re.compile(r"^ {0,3}(#{1,6})(?:[ \t]+(.*?))?(?:[ \t]+#+)?[ \t]*$")
FENCE = re.compile(r"^ {0,3}(`{3,}|~{3,})(.*)$")
SETEXT = re.compile(r"^ {0,3}(=+|-+)[ \t]*$")
RULE = re.compile(r"^ {0,3}([-*_])(?:[ \t]*\1){2,}[ \t]*$")
CONTAINER = re.compile(r"^ {0,3}(?:>|(?:[-+*]|\d{1,9}[.)])(?:[ \t]|$))")
LIST_ITEM = re.compile(r"^( *)([-+*]|\d{1,9}[.)])( +|$)")
COMMENT_BLOCK = re.compile(r"^ {0,3}<!--")
# The block tags pull requests use, or a tag alone on its line; inline HTML starts an ordinary paragraph.
HTML_BLOCK = re.compile(r"^ {0,3}<(?:/?(?:details|summary|div|p|table|thead|tbody|tr|td|th|ul|ol|li|h[1-6]|hr|center|pre)\b"
                        r"|/?[a-z][^<>]*>[ \t]*$)", re.IGNORECASE)
BACKTICKS = re.compile(r"`+")
LINE_END = re.compile(r"[ \t]*(?=\n|\Z)")
BLANK_LINE = re.compile(r"\n[ \t]*\n")
MAX_LENGTH = 100000


def closes_fence(marker, fence):
    """A closing fence is the opener's character, at least as long, with nothing after it but spaces (CommonMark): a
    "```html" line inside a ``` block is content, not its end."""
    return (marker is not None and marker.group(1)[0] == fence[0] and len(marker.group(1)) >= len(fence)
            and not marker.group(2).strip(" \t"))


def strip_text_comments(text):
    """Drop closed HTML comments from markdown text, keeping code spans as written. An unclosed "<!--" is text."""
    out, pos = [], 0
    while True:
        start = text.find("<!--", pos)
        tick = text.find("`", pos, start if start >= 0 else len(text))
        if tick >= 0:
            # A code span runs to the next backtick string of the same length in its paragraph; an unmatched one is
            # literal backticks.
            run = BACKTICKS.match(text, tick).end() - tick
            paragraph = BLANK_LINE.search(text, tick)
            close = re.compile(rf"(?<!`)`{{{run}}}(?!`)").search(text, tick + run, paragraph.start() if paragraph else len(text))
            end = close.end() if close else tick + run
            out.append(text[pos:end])
            pos = end
            continue
        if start < 0:
            break
        end = text.find("-->", start + 4)
        if end < 0:
            break
        out.append(text[pos:start])
        pos = end + 3
        rest = LINE_END.match(text, pos)
        if rest:
            # Spaces left around a removed comment must not become a hard line break.
            out[-1] = out[-1].rstrip(" \t")
            pos = rest.end()
    out.append(text[pos:])
    return "".join(out)


def leaves_comment_open(text):
    """Whether the text ends inside an HTML comment that a later "-->" would close."""
    return strip_text_comments(text + "\n-->") != strip_text_comments(text) + "\n-->"


def read_blocks(lines):
    """Yield (line, is_code) without closed HTML comments (the template's guidance), leaving code blocks (fenced or
    indented) and code spans alone. A comment that starts a line is a block of its own (CommonMark), so a fence inside it opens nothing."""
    lines, prose, fence, index = list(lines), [], None, 0
    # Whether an indented line continues the text above it, and where the text of each open list item starts: a line four
    # columns deeper than that is code, unless it continues a paragraph.
    continues, items = False, []

    def flush():
        text = strip_text_comments("\n".join(prose)).split("\n") if prose else []
        prose.clear()
        return [(line, False) for line in text]

    def in_open_comment():
        """Whether the fence at index is inside a comment begun mid-line: the comment ends below, and the fence never does.
        (Strictly the fence wins, but then an example in the guidance would turn every later section into notes.)"""
        opener = FENCE.match(lines[index]).group(1)
        return (any("-->" in later for later in lines[index + 1:]) and leaves_comment_open("\n".join(prose))
                and not any(closes_fence(FENCE.match(later), opener) for later in lines[index + 1:]))

    def is_indented_code(text):
        """Whether the line at index, with its tabs expanded, is indented code. Inside a comment begun mid-line it is not."""
        return (not continues and len(text) - len(text.lstrip()) >= (items[-1] if items else 0) + 4
                and not (any("-->" in later for later in lines[index:]) and leaves_comment_open("\n".join(prose))))

    while index < len(lines):
        line = lines[index]
        marker = FENCE.match(line)
        expanded = line.expandtabs(4)
        if not fence and expanded.strip() and not continues:
            while items and len(expanded) - len(expanded.lstrip()) < items[-1]:
                items.pop()
        if fence:
            yield line, True
            if closes_fence(marker, fence):
                fence = None
        elif marker and not (marker.group(1)[0] == "`" and "`" in marker.group(2)) and not in_open_comment():
            # (Backticks after the opening ones make it a code span, not a fence.)
            yield from flush()
            fence, continues = marker.group(1), False
            yield line, True
        elif expanded.strip() and is_indented_code(expanded):
            yield from flush()
            yield line, True
        elif COMMENT_BLOCK.match(line):
            yield from flush()
            start, last = line.index("<!--") + 4, index
            end = line.find("-->", start)
            while end < 0 and last + 1 < len(lines):
                last += 1
                end = lines[last].find("-->")
            # What follows the comment on its last line is text; an unclosed comment is text too.
            prose.append(line if end < 0 else lines[last][end + 3:].lstrip(" \t"))
            continues = bool(prose[-1].strip())
            index = index if end < 0 else last
        else:
            prose.append(line)
            continues = bool(line.strip()) and not (HEADING.match(line) or RULE.match(line))
            item = None if RULE.match(line) else LIST_ITEM.match(expanded)
            if item:
                start, gap = item.end(2), len(item.group(3))
                while items and len(item.group(1)) < items[-1]:
                    items.pop()
                items.append(start + (gap if 1 <= gap <= 4 else 1))
        index += 1
    yield from flush()


def join_lines(collected):
    """The text of (line, is_code) pairs as written, less the blank lines around it and the runs of them that removed
    comments leave in prose (code, fenced or indented, keeps its own)."""
    out, blanks, ends_in_code = [], [], False
    for line, is_code in collected:
        if not is_code and not line.strip():
            blanks.append(line)
            continue
        if out:
            out.extend(blanks if line.startswith(("    ", "\t")) else [""] * min(len(blanks), 1))
        blanks = []
        out.append(line)
        ends_in_code = is_code
    return "\n".join(out).rstrip("\n" if ends_in_code else None)


def extract_summary(body):
    """Return the text under the first "Summary" heading, without HTML comments, or ""."""
    collected, level = None, 0
    # The open paragraph's lines (a Setext underline makes them a heading), whether an open list, quote, HTML or indented
    # code block holds the text instead (a "---" below it is a rule), and whether an indented line would continue a list.
    paragraph, contained, in_list = [], False, False
    for line, is_code in read_blocks((body or "").replace("\r\n", "\n").replace("\r", "\n").split("\n")):
        depth, title, heading_lines = 0, "", 0
        heading = None if is_code else HEADING.match(line)
        underline = None if is_code or not paragraph else SETEXT.match(line)
        if is_code or not line.strip():
            paragraph, contained = [], False
        elif heading:
            depth, title = len(heading.group(1)), heading.group(2) or ""
            paragraph, contained, in_list = [], False, False
        elif underline:
            depth, title, heading_lines = 1 if underline.group(1)[0] == "=" else 2, " ".join(paragraph), len(paragraph)
            paragraph = []
        elif RULE.match(line):
            paragraph, contained, in_list = [], False, False
        elif CONTAINER.match(line):
            paragraph, contained, in_list = [], True, True
        elif not contained:
            indent = len(line.expandtabs(4)) - len(line.expandtabs(4).lstrip())
            if not paragraph and (indent >= 4 or in_list and indent >= 2 or HTML_BLOCK.match(line)):
                contained = True
            else:
                paragraph.append(line.strip())
                in_list = False

        if depth and collected is None:
            if title.strip().rstrip(":").strip().lower() == "summary":
                collected, level = [], depth
            continue
        if depth and depth <= level:
            # The text of a Setext heading was collected before its underline showed what it was.
            del collected[len(collected) - heading_lines:]
            break
        if collected is not None:
            collected.append((line, is_code))
    return join_lines(collected or [])


def find_pull_request(api, repo, commit, token):
    """Return the merged pull request GitHub links to the commit, or None."""
    headers = {"Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28",
               "User-Agent": "resgrid-release-notes"}
    parsed = urllib.parse.urlsplit(api)
    if parsed.scheme != "https" or not parsed.hostname:
        raise ValueError("GITHUB_API_URL must be an https URL")
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = urllib.request.Request(f"{api}/repos/{repo}/commits/{commit}/pulls?per_page=100", headers=headers)
    for attempt in range(4):
        try:
            with urllib.request.urlopen(request, timeout=30) as response:
                pulls = json.load(response)
            break
        except urllib.error.HTTPError as error:
            if error.code != 429 and error.code < 500 or attempt == 3:
                raise
        except (OSError, http.client.HTTPException):
            # URLError, timeouts and resets are OSErrors; a body cut off mid-read is an HTTPException (IncompleteRead).
            if attempt == 3:
                raise
        time.sleep(2 ** attempt)
    merged = [p for p in pulls if p.get("merged_at")]
    return next((p for p in merged if p.get("merge_commit_sha") == commit), merged[0] if merged else None)


def commit_subject(commit):
    try:
        return subprocess.run(["git", "log", "-1", "--format=%s", commit], capture_output=True, text=True,
                              check=True).stdout.strip()
    except (OSError, subprocess.CalledProcessError):
        return ""


def warn(message):
    print(f"::warning title=Release summary::{message}" if os.environ.get("GITHUB_ACTIONS") else f"warning: {message}",
          file=sys.stderr)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--repo", default=os.environ.get("GITHUB_REPOSITORY"))
    parser.add_argument("--commit", default=os.environ.get("GITHUB_SHA"))
    parser.add_argument("--body-file", type=Path, help="Read the pull request body from a file instead of the GitHub API")
    args = parser.parse_args()

    if args.body_file:
        summary, fallback = extract_summary(args.body_file.read_text(encoding="utf-8")), ""
    else:
        if not args.repo or not args.commit:
            parser.error("--repo and --commit (or GITHUB_REPOSITORY and GITHUB_SHA) are required")
        api = os.environ.get("GITHUB_API_URL", "https://api.github.com").rstrip("/")
        summary, fallback = "", ""
        try:
            pull = find_pull_request(api, args.repo, args.commit, os.environ.get("GITHUB_TOKEN"))
            if not pull:
                warn(f"No merged pull request is linked to {args.commit[:12]}; using the commit subject.")
        except (OSError, http.client.HTTPException, ValueError) as error:
            reason = f"HTTP {error.code}" if isinstance(error, urllib.error.HTTPError) else type(error).__name__
            warn(f"Could not read the pull request for {args.commit[:12]} ({reason}); using the commit subject.")
            pull = None
        if pull:
            summary, fallback = extract_summary(pull.get("body")), (pull.get("title") or "").strip()
            if not summary:
                warn(f"Pull request #{pull['number']} has no Summary text; using its title.")
        else:
            fallback = commit_subject(args.commit)

    text = (summary or fallback)[:MAX_LENGTH].rstrip("\n")
    with open(args.output, "w", encoding="utf-8", newline="\n") as output:
        output.write(text + "\n" if text else "")
    print(f"Release summary: {len(text)} characters")


if __name__ == "__main__":
    main()
