#!/usr/bin/env bash

# SPDX-License-Identifier: GPL-3.0
# Copyright (C) 2026 IcedVodka
# Copyright (C) 2026 wentywenty
# Copyright (C) 2026 cwl
# Copyright (C) 2026 Guangxin YANG

# Source this file in Bash to activate a virtualenv with the local SDK installed.
if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then
    printf 'Use: source %s\n' "$0" >&2
    exit 1
fi
_rphand_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)" || return 1
_rphand_python="${RPHAND_PYTHON:-python3}"
_rphand_venv="${RPHAND_VENV:-$_rphand_root/.venv}"
if [[ ! -x "$_rphand_venv/bin/python" ]]; then
    "$_rphand_python" -m venv "$_rphand_venv" || return 1
    "$_rphand_venv/bin/python" -m pip install --quiet --upgrade pip || return 1
    "$_rphand_venv/bin/python" -m pip install --quiet "$_rphand_root" || return 1
fi
# shellcheck disable=SC1091
source "$_rphand_venv/bin/activate"
"$_rphand_venv/bin/python" -c 'import rphand; print("rphand:", rphand.__file__)' || return 1
unset _rphand_python _rphand_venv _rphand_root
