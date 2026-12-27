#!/bin/sh
# ---- Change these lines, then run this file ----------------------------------
# The PostgreSQL database of the server.
export ConnectionStrings__Neox="Host=localhost;Database=neox;Username=neox;Password=choose-a-password"
# Where the server listens. 0.0.0.0 lets other devices in your network reach it.
export ASPNETCORE_URLS="http://0.0.0.0:5080"
# The password of the first user, "admin". It only counts on the first start.
# Without this line the server makes one up and prints it once.
# export Admin__Password="put-a-password-here"
# ------------------------------------------------------------------------------

cd "$(dirname "$0")" || exit 1
exec ./Neox.Server
