# The firmware of an edge.sensor. The version and the number of a release come from the build:
#   idf.py -DVERSION=1.1.0 -DNUMBER=2 build
cmake_minimum_required(VERSION 3.22)
set(VERSION "1.0.0" CACHE STRING "What the device reports as its software version")
set(NUMBER "1" CACHE STRING "Rises with each release; a device never installs a lower one")
set(PROJECT_VER "${VERSION}")
set(COMPONENTS main)
include($ENV{IDF_PATH}/tools/cmake/project.cmake)
project(edge_sensor)
