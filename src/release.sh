#!/usr/bin/env bash
# Выпуск. Запускает задание release в .github/workflows/build.yml, когда прошли все проверки этого же запуска.
# Кладёт в ветку updates только exe/TelegramHub.exe под именем с номером версии и update.json.
set -euo pipefail
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' src/App/App.csproj)
FILE=TelegramHub-$VERSION.exe
URL=https://x-access-token:$TOKEN@github.com/$GITHUB_REPOSITORY.git
if git ls-remote --exit-code "$URL" refs/heads/updates > /dev/null; then
  git clone -q --single-branch -b updates "$URL" dst
else
  git init -q -b updates dst
fi
[ ! -e "dst/$FILE" ] || { echo "Версия $VERSION уже выпущена"; exit 1; }
cp exe/TelegramHub.exe "dst/$FILE"
printf '{"version":"%s","file":"%s","sha256":"%s"}\n' "$VERSION" "$FILE" "$(sha256sum "dst/$FILE" | cut -d' ' -f1)" > dst/update.json
cd dst
git add "$FILE" update.json
git -c user.name=github-actions -c user.email=41898282+github-actions[bot]@users.noreply.github.com commit -qm "Версия $VERSION"
git push -q "$URL" HEAD:updates
echo "Выпущена версия $VERSION"
