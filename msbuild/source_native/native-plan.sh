#!/bin/bash
# Keep compiler and linker output modes independent of the worker's umask.
umask 022
exec "$@"
