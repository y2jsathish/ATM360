#!/usr/bin/env bash
# Automated validation: structure, evidence hashes, verdicts. Usage: validate.sh [--vendor DN] [--require certified|conditional]
# Exit 0 ok, 1 verdict below --require, 2 data or evidence problems.
set -euo pipefail
here="$(cd "$(dirname "$0")/.." && pwd)"
repo="$(cd "$here/.." && pwd)"
dotnet run --project "$repo/src/Certification/ATM360.VendorCertification" -c Release -- validate --root "$here" "$@"
