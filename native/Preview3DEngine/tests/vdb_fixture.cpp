// Writes OpenVDB fixtures the C ABI cannot produce (arbitrary sparse index coordinates).
#include <openvdb/io/Stream.h>
#include <openvdb/openvdb.h>

#include <filesystem>
#include <fstream>

void WriteTwoVoxelVdb(const std::filesystem::path& path, int low, int high)
{
    openvdb::initialize();
    const openvdb::FloatGrid::Ptr grid = openvdb::FloatGrid::create(0.0f);
    grid->setName("density");
    grid->setGridClass(openvdb::GRID_FOG_VOLUME);
    grid->tree().setValueOn(openvdb::Coord(low), 1.0f);
    grid->tree().setValueOn(openvdb::Coord(high), 1.0f);
    std::ofstream file(path, std::ios::binary | std::ios::trunc);
    openvdb::io::Stream(file).write(openvdb::GridCPtrVec{grid});
}
