cmake_minimum_required(VERSION 3.20)
project(NeuralCoopVecPlugin LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 17)
set(CMAKE_CXX_STANDARD_REQUIRED ON)

# Paths (override via -D if needed)
set(UNITY_PLUGIN_API_DIR "D:/Program Files/Unity 7000.0.0a16/Editor/Data/PluginAPI" CACHE PATH "Unity PluginAPI headers directory")
set(UNITY_PLUGINS_OUT_DIR "${CMAKE_CURRENT_SOURCE_DIR}/../../Assets/Plugins/x86_64" CACHE PATH "Unity Assets/Plugins/x86_64 output directory")

find_package(Vulkan REQUIRED)

add_library(NeuralCoopVecPlugin SHARED
    src/PluginMain.cpp
    src/NeuralCoopVecInfer_spv.h
)

target_include_directories(NeuralCoopVecPlugin PRIVATE
    "${UNITY_PLUGIN_API_DIR}"
    "${CMAKE_CURRENT_SOURCE_DIR}/src"
)

target_link_libraries(NeuralCoopVecPlugin PRIVATE
    Vulkan::Vulkan
)

# Automatically copy built DLL into Unity Assets/Plugins/x86_64
add_custom_command(TARGET NeuralCoopVecPlugin POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E make_directory "${UNITY_PLUGINS_OUT_DIR}"
    COMMAND ${CMAKE_COMMAND} -E copy_if_different
        "$<TARGET_FILE:NeuralCoopVecPlugin>"
        "${UNITY_PLUGINS_OUT_DIR}/$<TARGET_FILE_NAME:NeuralCoopVecPlugin>"
    COMMENT "Copying NeuralCoopVecPlugin.dll to Unity Assets/Plugins/x86_64"
)
