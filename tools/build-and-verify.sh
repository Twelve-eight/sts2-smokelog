#!/usr/bin/env bash
# build-and-verify.sh - build SmokeLog, deploy it, and report the last session's regression verdict.
#
# Usage: build-and-verify.sh [--no-deploy]
#
# The regression checks run IN GAME (they need a real session), so this script cannot gate on them
# for a fresh build with no run. It does the two things it can:
#   1. build + deploy (so the next run uses the new binary), and
#   2. re-evaluate the NEWEST existing session, so a developer who has just played a game sees the
#      verdict immediately after a build.
#
# Exit code: 0 on a clean build (regardless of the session verdict), 1 on a build failure.
# The session verdict is printed with tools/regression-check.py's own exit code (0/1/2).

set -u

REPO='G:/omp works/Sts/sts2-smokelog'
# MSYS (Git Bash) rewrites a leading /p: into a Windows path, so the -p: spelling is used.
# Both properties point at the same directory; the values are quoted for the backslash.
OBJ_DIR='G:\\tmp\\smokelog-obj\\'
DEPLOY_A='E:/sts2smokeA/mods/SmokeLog'
DEPLOY_B='E:/sts2smokeB/mods/SmokeLog'
NO_DEPLOY=0
[ "${1:-}" = "--no-deploy" ] && NO_DEPLOY=1

cd "$REPO" || exit 1

echo "=== build ==="
dotnet build mod/SmokeLog.csproj -c Release \
  "-p:BaseIntermediateOutputPath=$OBJ_DIR" \
  "-p:MSBuildProjectExtensionsPath=$OBJ_DIR" 2>&1 | tail -6
BUILD_RC=${PIPESTATUS[0]}
if [ "$BUILD_RC" -ne 0 ]; then
  echo "!!! build failed (rc=$BUILD_RC)"
  exit 1
fi

DLL='G:\omp works\.tmp\smokelog-build\bin\Release\SmokeLog.dll'
if [ "$NO_DEPLOY" -eq 0 ]; then
  echo "=== deploy ==="
  cp "$DLL" "$DEPLOY_A/" && echo "  -> $DEPLOY_A"
  cp "$DLL" "$DEPLOY_B/" && echo "  -> $DEPLOY_B"
fi

echo "=== regression verdict (newest session) ==="
python tools/regression-check.py --dir 'G:\omp works\.tmp\smokelog'
RC=$?
case "$RC" in
  0) echo "(all executed checks passed)" ;;
  1) echo "(AT LEAST ONE CHECK FAILED)" ;;
  2) echo "(no checks ran yet - play a game, then re-run)" ;;
esac
exit 0
