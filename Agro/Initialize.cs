using System;
using System.Diagnostics;
using System.Numerics;
using AgentsSystem;
using Utils;

namespace Agro;

public static class Initialize
{
	/// <param name="settings">The request.</param>
	/// <param name="terrainOverride">An imported field, built before the world existed.</param>
	/// <param name="environment">The parsed datasets the request's <see cref="SimulationRequest.Environment"/>
	/// layers name by hash. Every simulated layer must find its dataset here.</param>
	public static AgroWorld World(SimulationRequest? settings, ISoilFormation terrainOverride, IReadOnlyList<EnvironmentDataset>? environment = null)
    {
        var world = new AgroWorld(settings);
        FirstStageInit(world);

        ISoilFormation soil;
        if (terrainOverride != null)
        {
            terrainOverride.SetWorld(world);
            soil = terrainOverride;
        }
		else
            soil = DefaultSoil(world);

        return SecondStageInit(settings, world, soil, environment);
    }

    public static AgroWorld World(SimulationRequest? settings, ImportedObjDataV2 terrainOverride, IReadOnlyList<EnvironmentDataset>? environment = null)
    {
        var world = new AgroWorld(settings);
        FirstStageInit(world);

        var soil = terrainOverride?.Faces?.Count > 0
			? new SoilFormationsList(world, terrainOverride, (settings.FieldModelFrame ?? FieldModelFrame.Default).Scale, settings.FieldItemRegex, settings.FieldItemRegexMaterial ?? false, world.FieldResolution, false)
			: DefaultSoil(world);

        return SecondStageInit(settings, world, soil, environment);
    }


	public static AgroWorld World(SimulationRequest? settings = null, IReadOnlyList<EnvironmentDataset>? environment = null)
    {
        var world = new AgroWorld(settings);
        FirstStageInit(world);
        return SecondStageInit(settings, world, DefaultSoil(world), environment);
    }

	/// <summary>
	/// Adds the obstacles of the request's environment layers to a world.
	/// </summary>
	/// <remarks>
	/// <para>
	/// A layer whose dataset is missing is an error, not a layer to skip. The request NAMED it,
	/// so running without it produces a simulation that completes, looks plausible, is filed
	/// under that request - and had no buildings shading it. The same argument that refuses a
	/// run whose field model has gone.
	/// </para>
	/// <para>
	/// Order is the request's layer order and, within a layer, the dataset's object order. It is
	/// part of what makes a run reproducible: obstacles are referred to by position.
	/// </para>
	/// </remarks>
	public static void AddEnvironment(AgroWorld world, SimulationRequest? settings, IReadOnlyList<EnvironmentDataset>? environment)
	{
		var layers = settings?.Environment;
		if (layers == null || layers.Length == 0) return;

		//One origin for every layer. Without an explicit one the first dataset's anchor serves,
		//for all of them - each layer falling back to its OWN anchor would stack two datasets
		//of the same city on top of each other.
		GeoReferenceRequest? origin = settings!.GeoReference;
		foreach (var layer in layers)
		{
			if (layer.Simulate == false) continue;
			EnvironmentDataset? dataset = null;
			if (environment != null && !string.IsNullOrEmpty(layer.Hash))
				foreach (var candidate in environment)
					if (string.Equals(candidate.Hash, layer.Hash, StringComparison.OrdinalIgnoreCase)
						&& (EnvironmentFormats.CategoryOfKind(layer.Kind) is not { } category || category == candidate.Category)
						&& candidate.Variant == EnvironmentDataset.VariantOf(layer.Placement, layer.Cutout))
					{
						dataset = candidate;
						break;
					}
			if (dataset == null)
				throw new InvalidOperationException(
					$"The environment dataset '{layer.Name ?? layer.Kind ?? "unnamed"}' ({Short(layer.Hash)}) is not available. " +
					"Load the file again before running this scenario.");

			if (dataset.Report is { Drawn: false })
				throw new InvalidOperationException($"'{layer.Name ?? dataset.Name}' has too many triangles to be simulated. Switch it off for the simulation.");

			origin ??= new GeoReferenceRequest { Crs = dataset.Crs, OriginE = dataset.AnchorE, OriginN = dataset.AnchorN, OriginH = dataset.AnchorH };
			foreach (var obstacle in dataset.BuildObstacles(origin, layer.Excluded))
				world.Add(obstacle);
		}

		static string Short(string? hash) => string.IsNullOrEmpty(hash) ? "no hash" : hash.Length > 12 ? hash[..12] : hash;
	}

    private static ISoilFormation DefaultSoil(AgroWorld world)
    {
        ISoilFormation soil;
        var cellCounts = new Vector3(world.FieldSize.X, world.FieldSize.Z, world.FieldSize.Y) / world.FieldResolution;
        var cellCountsInt = new Vector3i((int)Math.Round(cellCounts.X), (int)Math.Round(cellCounts.Y), (int)Math.Round(cellCounts.Z));
        soil = new SoilFormationRegularVoxels(world, "DEFAULT", cellCountsInt, new(world.FieldSize.X, world.FieldSize.Z, world.FieldSize.Y));
        return soil;
    }

    static SpeciesSettings? GetSpecies(SimulationRequest? settings, int plantIndex)
    {
        var name = settings.Plants[plantIndex].SpeciesName;
        if (string.IsNullOrEmpty(name))
            return null;

        var custom = settings.Species?.FirstOrDefault(x => string.Compare(x.Name, name, StringComparison.InvariantCultureIgnoreCase) == 0);
        var predefined = SpeciesSettings.Predefined.FirstOrDefault(x => string.Compare(x.Name, name, StringComparison.InvariantCultureIgnoreCase) == 0);
        var result = custom ?? predefined;

        // The editor supplies numeric settings; complex runtime assets still come from the
        // named preset. Do not replace result afterwards or every numeric override is lost.
        if (result != null && predefined != null)
        {
            if (custom != null) custom.InheritMissingScapeEmergence(predefined);
            result.LeafMorphology = predefined.LeafMorphology;
            result.LeafPhenology = predefined.LeafPhenology;
            result.FlowerSettings = predefined.FlowerSettings;
            result.FruitSettings = predefined.FruitSettings;
        }

        return result;
    }

    private static AgroWorld SecondStageInit(SimulationRequest? settings, AgroWorld world, ISoilFormation soil, IReadOnlyList<EnvironmentDataset>? environment)
    {
        world.Add(soil);
        world.Soil = soil;

        PlantFormation2[] plantsFormation;
        var rnd = world.RNG;
        if (settings?.Plants != null)
        {
            var plantsCount = settings.Plants.Length;
            plantsFormation = new PlantFormation2[plantsCount];
            for (int i = 0; i < plantsCount; ++i)
            {
                var minVegTemp = rnd.NextFloat(8f, 10f);
                var soilIndex = settings.Plants[i].SoilIndex;

                var pos = settings.Plants[i].Position ?? world.Soil.GetRandomSeedPosition(rnd, soilIndex);
                pos.Y -= soil.GetMetricGroundDepth(pos.X, pos.Z, soilIndex);

                var seed = new SeedAgent(soilIndex, pos,
                                         rnd.NextPositiveFloat(0.02f),
                                         new Vector2(minVegTemp, minVegTemp + rnd.NextFloat(8f, 14f)));
                var species = GetSpecies(settings, i);
                Console.WriteLine($"Species lookup: {species?.Name ?? "null"}, BudLength: {species?.FlowerSettings.BudLength ?? -1}");
                plantsFormation[i] = new PlantFormation2(world, species ?? SpeciesSettings.Default, soil, seed, rnd, world.HoursPerTick);
            }
        }
        else
        {
            const int plantsCount = 1;
            plantsFormation = new PlantFormation2[plantsCount];
            for (int i = 0; i < plantsCount; ++i)
            {
                var minVegTemp = rnd.NextFloat(8f, 10f);
                var soilIndex = (int)rnd.NextUInt((uint)world.Soil.FieldsCount);
                var pos = new Vector3(world.FieldSize.X * rnd.NextFloat(),
                                    -rnd.NextPositiveFloat(0.04f),
                                    world.FieldSize.Y * rnd.NextFloat()); //Y because Z is depth
                var seed = new SeedAgent(soilIndex, pos,
                                            rnd.NextPositiveFloat(0.02f),
                                            new Vector2(minVegTemp, minVegTemp + rnd.NextFloat(8f, 14f)));
                plantsFormation[i] = new PlantFormation2(world, SpeciesSettings.Default, soil, seed, rnd, world.HoursPerTick);
            }
        }
        world.AddRange(plantsFormation);

        if (settings?.Obstacles != null)
            foreach (var obstacle in settings.Obstacles)
                switch (obstacle.Type.ToLower())
                {
                    case "wall":
                        world.Add(new Wall(obstacle.Length ?? (obstacle.Radius.HasValue ? obstacle.Radius.Value * 2f : 1f), obstacle.Height ?? 1f, obstacle.Thickness ?? 0.1f, obstacle.Position ?? Vector3.Zero, obstacle.Orientation ?? 0f, obstacle.Name));
                        break;
                    case "umbrella":
                        world.Add(new Umbrella(obstacle.Radius ?? (obstacle.Length.HasValue ? obstacle.Length.Value * 0.5f : 1f), obstacle.Height ?? 1f, obstacle.Thickness ?? 0.1f, obstacle.Position ?? Vector3.Zero, obstacle.Name));
                        break;
                    case "mesh": break; //should be already added in SetWorld
                    default: throw new ArgumentException($"There is no such obstacle type as {obstacle.Type}.");
                }

        //Last, after the imported field's own obstacles (added in SetWorld) and the request's
        //primitives, so adding surroundings to a scenario leaves every existing obstacle at the
        //position it had.
        AddEnvironment(world, settings, environment);

        return world;
    }

    private static void FirstStageInit(AgroWorld world)
    {
        //Ahead of irradiance, so the light model measures geometry that has already been
        //pushed out of the walls and troughs rather than geometry that is still inside them.
        world.AddCallback(world.Collisions.Tick);
        world.AddCallback(world.Irradiance.Tick);

        world.StreamExporterFunc = world.Irradiance.ExportToStream;
        world.RendererName = "unknown";
    }
}
