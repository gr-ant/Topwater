#!/bin/bash
# Usage: stats.sh FILE COLUMN
file=$1 column=$2
awk -F, -v col="$column" '
  NR == 1 { for (i = 1; i <= NF; i++) if ($i == col) c = i; if (!c) { print "no column " col > "/dev/stderr"; exit 2 }; next }
  { n++; sum += $c }
  END { if (c) printf "rows=%d sum=%g mean=%g\n", n, sum, n ? sum / n : 0 }
' "$file"
