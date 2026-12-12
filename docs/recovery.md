# Восстановление окружения после сброса песочницы

Что сохраняется между перезапусками: всё внутри `/home/z/my-project/`.
Что НЕ сохраняется: apt-пакеты (xvfb, mesa), процессы, переменные окружения.

## Карта путей

| Что | Где |
|---|---|
| Код проекта (git-репозиторий) | `/home/z/my-project/godot_osm_render` |
| Godot 4.7.2 .NET | `/home/z/my-project/tools/godot/Godot_v4.7.2-stable_mono_linux_x86_64/Godot_v4.7.2-stable_mono_linux.x86_64` |
| .NET 8 SDK | `/home/z/my-project/tools/dotnet/dotnet` |
| Токены Mapbox (не в git!) | `/home/z/my-project/secrets/mapbox_tokens.json` |
| Токен GitHub для пуша | на диске НЕ хранится (с 2026-12-09): выдаётся пользователем в чате разово, см. «Пуш в GitHub» |
| Кэш тайлов | `/home/z/my-project/tile_cache/{terrain,satellite}` |
| Вспомогательные скрипты | `/home/z/my-project/scripts/` |
| Локальные заметки песочницы | `/home/z/my-project/scripts/NOTES_SANDBOX.md` |
| Скриншоты прогонов | `/home/z/my-project/godot_osm_render/screenshots/` |
| Логи прогонов | `/home/z/my-project/godot_osm_render/docs/logs/` |

## Порядок восстановления

1. **APT-пакеты** (если пропали): `sudo apt-get install -y xvfb mesa-utils libgl1-mesa-dri`
   (в текущей песочнице нет sudo — если пакетов нет, проверить `ls /usr/lib/x86_64-linux-gnu/dri/swrast_dri.so`;
   в прошлых запусках xvfb и mesa уже были в базовом образе).
   ВНИМАНИЕ (2026-11-28): в свежих базовых образах есть `Xvfb`, но **нет `xauth`** —
   `xvfb-run` падает («xauth command not found»). `scripts/run_stage1.sh` запускает
   `Xvfb :N` напрямую (N = 90 + RANDOM%20) без аутентификации — не откатывать на xvfb-run.

2. **Переменные окружения**: `source /home/z/my-project/scripts/env.sh`
   (задаёт `DOTNET_ROOT`, `GODOT_BIN`, пути к токенам/кэшу).
   Если `scripts/env.sh` потерян (workspace вне git) — минимум вручную:
   `export GOR_TOKENS_FILE=/home/z/my-project/secrets/mapbox_tokens.json`
   (без него CI-прогон падает «Не найден файл токенов Mapbox»), плюс
   `DOTNET_ROOT`/`GODOT_BIN` из карты путей выше. CI смен (llvmpipe
   ~×6 медленнее игрового времени после рецикла 2026-12-13): гонять с
   `GOR_GRASS=0 GOR_SHADOWS=0 GOR_NO_LABELS=1 GOR_MIPMAPS=0 GOR_STREAM=0`,
   окно Xvfb 1280x720, таймаут ≥ 1200 с.

3. **Godot и .NET** лежат в `/home/z/my-project/tools/` и перезапуск песочницы переживают.
   Если пропали — переустановка:
   - .NET: `bash /home/z/my-project/scripts/dotnet-install.sh --channel 8.0 --install-dir /home/z/my-project/tools/dotnet`
   - Godot (проверено 2026-12-09):
     `curl -sSL -o /tmp/godot_mono.zip https://github.com/godotengine/godot/releases/download/4.7.2-stable/Godot_v4.7.2-stable_mono_linux_x86_64.zip && unzip -q -o /tmp/godot_mono.zip -d /home/z/my-project/tools/godot/ && chmod +x /home/z/my-project/tools/godot/Godot_v4.7.2-stable_mono_linux_x86_64/Godot_v4.7.2-stable_mono_linux.x86_64`
     (бывший `scripts/fetch_godot.sh` потерян при пересоздании песочницы и не восстанавливался)

4. **Сборка**: `cd /home/z/my-project/godot_osm_render && $DOTNET_ROOT/dotnet build`

5. **Прогон этапа 1 со скриншотами**: `bash /home/z/my-project/scripts/run_stage1.sh`

6. **Проверка скриншотов на «пустоту»**: `python3 /home/z/my-project/scripts/verify_shots.py godot_osm_render/screenshots/stage1_pose*.png`

## Пуш в GitHub

Рабочий репозиторий с 2026-12-09: `https://github.com/fire64/osm_render_sandbox.git` —
полная история перенесена с `fire64/godot_osm_render` (177 коммитов, main @ e08c88a,
SHA совпадает). `origin` указывает на новый репозиторий, чистый URL **без токена**.

**Постоянное правило (договорённость с пользователем 2026-12-09): коммит → немедленный
пуш.** После каждого `git commit` в том же шаге делать fetch-сверку и push; локальных
«накопленных» коммитов не оставлять.

```bash
cd /home/z/my-project/godot_osm_render
git fetch origin && git status   # сверка с origin/main перед пушем (правило AGENT_RULES)
git add -A && git commit -m "..."
# токен запрашивается у пользователя в чате разово и на диск не пишется;
# вывод пуша маскировать (sed), чтобы токен не попал в логи:
git push "https://oauth2:$GH_TOKEN@github.com/fire64/osm_render_sandbox.git" main:main
```

В истории есть файл `core` (~75 МБ, крэш-дамп из старого коммита; сейчас в `.gitignore`) —
GitHub даёт warning GH001, лимит не превышен. Чистка через `git-filter-repo` перепишет
историю — не делать без явного решения пользователя.

## Известные особенности

- Godot 4.7: `Mesh.ArrayType.TexUV` (не TexUv), `Rect2I` (заглавная I),
  `Image.LoadPngFromBuffer/LoadJpgFromBuffer` — инстанс-методы, возвращают `Error`.
- Спутниковые тайлы Mapbox приходят JPEG-ом при расширении `.png` — загрузчик `src/ImageLoader.cs` определяет формат по магическим байтам.
- Рендер: только `gl_compatibility` + `--rendering-driver opengl3`; Vulkan ICD в песочнице нет.
- Для llvmpipe: `LIBGL_ALWAYS_SOFTWARE=1 GALLIUM_DRIVER=llvmpipe` (задаются в `run_stage1.sh`).
- `ilspycmd` (если нужен разбор API GodotSharp): `~/.dotnet/tools/ilspycmd`, запускать с `DOTNET_ROLL_FORWARD=LatestMajor`.
- Песочница (2026-12-09): Overpass API недоступен (`overpass-api.de` — network unreachable, зеркала — HTTP 429 / DNS) — `GOR_OSM_SRC=auto` корректно падает на фолбэк `osmapi` (работает, медленнее: Москва ≈16 запросов за ~16 с).
- Песочница (2026-12-09): Москва-Сити (дефолтный центр) убивается OOM-killer на 4 ГБ RAM (~4.3 млн вершин OSM-мешей). Для прогонов брать Ейск: `GOR_CENTER_LAT=46.737291 GOR_CENTER_LON=38.288904` (~2.1 млн вершин, полный автопрогон ~60 с; эталонная поза `GOR_POSE=912,368,-39,21,-16` проходит с травой).
