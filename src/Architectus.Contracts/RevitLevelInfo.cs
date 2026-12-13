using System;

namespace Architectus.Contracts
{
    /// <summary>
    /// Informação individual de um nível (pavimento) do projeto Revit.
    /// </summary>
    public sealed class RevitLevelInfo
    {
        /// <summary>
        /// Construtor para desserialização JSON e uso direto.
        /// </summary>
        public RevitLevelInfo(long elementId, string uniqueId, string name, double elevationMeters, bool? isBuildingStory)
        {
            if (string.IsNullOrWhiteSpace(uniqueId))
            {
                throw new ArgumentException("UniqueId cannot be null or whitespace.", nameof(uniqueId));
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Name cannot be null or whitespace.", nameof(name));
            }

            ElementId = elementId;
            UniqueId = uniqueId;
            Name = name;
            ElevationMeters = elevationMeters;
            IsBuildingStory = isBuildingStory;
        }

        /// <summary>
        /// Cria um RevitLevelInfo com elevação já convertida para metros.
        /// </summary>
        public static RevitLevelInfo Create(long elementId, string uniqueId, string name, double elevationMeters, bool? isBuildingStory)
        {
            return new RevitLevelInfo(elementId, uniqueId, name, elevationMeters, isBuildingStory);
        }

        /// <summary>
        /// Factory de produção que aceita elevação interna (unidades Revit) e um conversor.
        /// Usado pelo add-in real com UnitUtils.ConvertFromInternalUnits(..., UnitTypeId.Meters).
        /// Testes podem injetar um dublê de conversão.
        /// </summary>
        public static RevitLevelInfo CreateFromInternalElevation(
            long elementId,
            string uniqueId,
            string name,
            double internalElevation,
            Func<double, double> toMetersConverter,
            bool? isBuildingStory)
        {
            double elevationMeters = toMetersConverter(internalElevation);
            return new RevitLevelInfo(elementId, uniqueId, name, elevationMeters, isBuildingStory);
        }

        /// <summary>
        /// Identificador numérico do elemento no documento (ElementId.IntegerValue).
        /// </summary>
        public long ElementId { get; }

        /// <summary>
        /// Identificador único estável do elemento (UniqueId).
        /// </summary>
        public string UniqueId { get; }

        /// <summary>
        /// Nome do nível conforme exibido no Revit.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Elevação do nível em metros, convertida de unidades internas do Revit via API oficial.
        /// Precisão total preservada; arredondamento é responsabilidade da apresentação.
        /// </summary>
        public double ElevationMeters { get; }

        /// <summary>
        /// Indica se o nível é classificado como pavimento (building story).
        /// <c>true</c> = classificado como pavimento; <c>false</c> = não é pavimento (auxiliar, referência, etc.);
        /// <c>null</c> = classificação indisponível (parâmetro não acessível, modelo vinculado, etc.) — não inventar valores.
        /// </summary>
        public bool? IsBuildingStory { get; }
    }
}