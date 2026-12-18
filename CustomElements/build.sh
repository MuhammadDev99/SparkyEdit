#!/bin/sh
# Builds every element worker next to its manifest. Run it after changing common/ or an element's main.cpp.
set -e
cd "$(dirname "$0")"
build() { g++ -O2 -std=c++17 -Wall "$1/main.cpp" -o "$1/$2" && echo "built $1/$2"; }
build time-counter time_counter
build procedural-tree procedural_tree
build fireworks fireworks
build balloon-pop balloon_pop
