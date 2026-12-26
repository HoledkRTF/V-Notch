import json
import re
import sys
from pathlib import Path

LOCALES_DIR = Path(__file__).resolve().parent.parent / 'Locales'
EN_PATH = LOCALES_DIR / 'en.json'
PLACEHOLDER_RE = re.compile(r'\{[0-9]+\}')
_EN_CACHE = {}


def _load_en(en_path):
    stat = en_path.stat()
    cache_key = (str(en_path), stat.st_mtime_ns, stat.st_size)
    cached = _EN_CACHE.get(cache_key)
    if cached is None:
        with open(en_path, encoding='utf-8-sig') as f:
            en = json.load(f)
        placeholders = {
            key: sorted(PLACEHOLDER_RE.findall(value))
            for key, value in en.items()
            if isinstance(value, str) and '{' in value
        }
        cached = (en, placeholders)
        _EN_CACHE.clear()
        _EN_CACHE[cache_key] = cached
    return cached


def validate_locale(lang_code, locales_dir=LOCALES_DIR):
    en_path = locales_dir / 'en.json'
    if not en_path.is_file():
        return False, f"Baseline locale file not found: {en_path}"
    en, en_placeholders = _load_en(en_path)

    path = locales_dir / f'{lang_code}.json'
    try:
        with open(path, encoding='utf-8-sig') as f:
            target = json.load(f)
    except Exception as e:
        return False, f"Failed to load {path}: {e}"

    en_keys = list(en.keys())
    target_keys = list(target.keys())

    en_key_set = set(en_keys)
    target_key_set = set(target_keys)
    missing = en_key_set - target_key_set
    extra = target_key_set - en_key_set

    errors = []
    if missing:
        errors.append(f"Missing {len(missing)} keys: {list(missing)[:5]}...")
    if extra:
        errors.append(f"Extra {len(extra)} keys: {list(extra)[:5]}...")
    if en_keys != target_keys:
        errors.append("Key ordering does not match en.json")

    # Check placeholders
    for k in en_keys:
        target_val = target.get(k)
        if not isinstance(target_val, str):
            continue
        en_val = en[k]
        if not isinstance(en_val, str):
            continue
        if '{' not in en_val and '{' not in target_val:
            continue
        en_ph = en_placeholders.get(k, [])
        target_ph = sorted(PLACEHOLDER_RE.findall(target_val))
        if en_ph != target_ph:
            errors.append(f"Key '{k}' placeholder mismatch: en={en_ph}, {lang_code}={target_ph}")

    if errors:
        return False, "\n".join(errors)
    return True, f"{lang_code} passed all checks ({len(target_keys)} keys)"

if __name__ == '__main__':
    locales_dir = Path(__file__).resolve().parent.parent / 'Locales'
    en_path = locales_dir / 'en.json'
    if not en_path.is_file():
        print(f"Baseline locale file not found: {en_path}", file=sys.stderr)
        sys.exit(1)

    langs = (
        sys.argv[1:]
        if len(sys.argv) > 1
        else [p.stem for p in sorted(locales_dir.glob('*.json')) if p.stem != 'en']
    )
    if not langs:
        print("No locale files found to validate.", file=sys.stderr)
        sys.exit(1)

    all_ok = True
    for l in langs:
        ok, msg = validate_locale(l, locales_dir)
        print(f"[{'OK' if ok else 'FAIL'}] {l}: {msg}")
        if not ok:
            all_ok = False
    sys.exit(0 if all_ok else 1)
