add_library(AudioIO SHARED
    AudioIO.c
    AudioIO.h
)

target_include_directories(AudioIO PRIVATE "${CMAKE_CURRENT_SOURCE_DIR}")

if(NOT WIN32)
    target_link_libraries(AudioIO PRIVATE dl pthread m)
    set_target_properties(AudioIO PROPERTIES
        C_VISIBILITY_PRESET hidden
    )
endif()
