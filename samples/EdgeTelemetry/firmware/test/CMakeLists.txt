# The protocol part of the firmware against the vectors, without a chip: idf.py --preview set-target linux build
cmake_minimum_required(VERSION 3.22)
set(EXTRA_COMPONENT_DIRS "../components")
set(COMPONENTS main)
include($ENV{IDF_PATH}/tools/cmake/project.cmake)
project(device_test)
