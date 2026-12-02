#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
XML_FILE="$SCRIPT_DIR/ext-idle-notify-v1.xml"
GEN_DIR="$SCRIPT_DIR/gen"
OUT_SO="$SCRIPT_DIR/libidle_wayland.so"

if ! command -v wayland-scanner >/dev/null 2>&1; then
    echo "Erro: 'wayland-scanner' nao encontrado. Instale o pacote de desenvolvimento Wayland (ex.: 'wayland' no Arch ou 'libwayland-dev wayland-protocols' no Debian/Ubuntu)." >&2
    exit 1
fi

if ! command -v gcc >/dev/null 2>&1; then
    echo "Erro: 'gcc' nao encontrado. Instale o compilador C para gerar '$OUT_SO' no Linux." >&2
    exit 1
fi

if [[ ! -f "$XML_FILE" ]]; then
    echo "Erro: protocolo '$XML_FILE' nao encontrado." >&2
    exit 1
fi

mkdir -p "$GEN_DIR"

wayland-scanner client-header "$XML_FILE" "$GEN_DIR/ext-idle-notify-v1-client-protocol.h"
wayland-scanner private-code "$XML_FILE" "$GEN_DIR/ext-idle-notify-v1-protocol.c"

gcc -shared -fPIC -O2 -Wall -Wextra \
    -I"$GEN_DIR" \
    "$SCRIPT_DIR/idle_wayland.c" \
    "$GEN_DIR/ext-idle-notify-v1-protocol.c" \
    -lwayland-client \
    -o "$OUT_SO"

echo "Wrapper compilado com sucesso: $OUT_SO"
