#!/usr/bin/env bash
# Выпуск: берёт .exe, который GitHub Actions собрал и проверил для текущего коммита main, и кладёт его в ветку updates.
# Туда попадают только .exe и update.json.
set -euo pipefail
cd "$(dirname "$0")/.."
SRC=testbox017-lab/telegram-hub
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/App/App.csproj)
[ -z "$(git status --porcelain)" ] || { echo "Есть незагруженные правки"; exit 1; }
# Через gh api: эти запросы работают и там, где gh run недоступен
RUN=$(gh api "repos/$SRC/actions/runs?branch=main&head_sha=$(git rev-parse HEAD)&status=success" -q '.workflow_runs[0].id // empty')
[ -n "$RUN" ] || { echo "Для этого коммита нет успешной сборки"; exit 1; }
TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
ART=$(gh api "repos/$SRC/actions/runs/$RUN/artifacts" -q '.artifacts[]|select(.name=="TelegramHub").id')
gh api "repos/$SRC/actions/artifacts/$ART/zip" > "$TMP/exe.zip"
python3 -m zipfile -e "$TMP/exe.zip" "$TMP/exe"
if git ls-remote --exit-code origin refs/heads/updates > /dev/null; then
  git clone -q --single-branch -b updates "$(git remote get-url origin)" "$TMP/dst"
else
  git init -q -b updates "$TMP/dst"
  git -C "$TMP/dst" remote add origin "$(git remote get-url origin)"
fi
FILE=TelegramHub-$VERSION.exe
[ ! -e "$TMP/dst/$FILE" ] || { echo "Версия $VERSION уже выпущена"; exit 1; }
cp "$TMP/exe/TelegramHub.exe" "$TMP/dst/$FILE"
printf '{"version":"%s","file":"%s","sha256":"%s"}\n' "$VERSION" "$FILE" "$(sha256sum "$TMP/dst/$FILE" | cut -d' ' -f1)" > "$TMP/dst/update.json"
cd "$TMP/dst"
git config user.name testbox017-lab
git config user.email 356609369+testbox017-lab@users.noreply.github.com
git add "$FILE" update.json
git commit -qm "Версия $VERSION"
git push -q origin HEAD:updates
echo "Выпущена версия $VERSION"
