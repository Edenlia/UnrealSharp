#include "Compilers/CSManagedStructCompiler.h"
#include "CSManager.h"
#include "ReflectionData/CSStructReflectionData.h"
#include "Types/CSScriptStruct.h"
#include "Factories/CSPropertyFactory.h"
#include "UnrealSharpUtils.h"

#if WITH_EDITOR
#include "UserDefinedStructure/UserDefinedStructEditorData.h"
#endif

UCSManagedStructCompiler::UCSManagedStructCompiler()
{
	FieldType = UCSScriptStruct::StaticClass();
}

void UCSManagedStructCompiler::Compile(UField* TypeToRecompile, const TSharedPtr<FCSManagedTypeDefinition>& ManagedTypeDefinition) const
{
	UCSScriptStruct* Struct = static_cast<UCSScriptStruct*>(TypeToRecompile);
	TSharedPtr<FCSStructReflectionData> StructReflectionData = ManagedTypeDefinition->GetReflectionData<FCSStructReflectionData>();
	
#if WITH_EDITOR
	TArray<TSharedPtr<FCSManagedTypeDefinition>> ManagedOwners;
	Struct->PrepareForRecompile(ManagedOwners);
#endif

	PurgeStruct(Struct);
	
	FCSPropertyFactory::CreateAndAssignProperties(Struct, StructReflectionData->Properties);
    
	Struct->Status = UDSS_UpToDate;
	if (!Struct->Guid.IsValid())
	{
		Struct->Guid = FCSUnrealSharpUtils::ConstructGUIDFromString(Struct->GetName());
	}
	
	Struct->Bind();
	Struct->StaticLink(true);
	Struct->Initialize();
	
	RegisterFieldToLoader(TypeToRecompile, ENotifyRegistrationType::NRT_Struct);

#if WITH_EDITOR
	UCSManager::Get().OnNewStructEvent().Broadcast(Struct);

	// Structs embedding this one still point at its previous layout and must be rebuilt against the new one,
	// as the editor recompiles user defined structs that contain a changed struct.
	for (const TSharedPtr<FCSManagedTypeDefinition>& ManagedOwner : ManagedOwners)
	{
		ManagedOwner->SetDirtyFlags(StructuralChanges);
		ManagedOwner->Compile();
	}
#endif
}

TSharedPtr<FCSTypeReferenceReflectionData> UCSManagedStructCompiler::CreateReflectionData() const
{
	return MakeShared<FCSStructReflectionData>();
}

void UCSManagedStructCompiler::PurgeStruct(UCSScriptStruct* Field)
{
	FCSUnrealSharpUtils::PurgeStruct(Field);
#if WITH_EDITORONLY_DATA
	Field->ErrorMessage.Empty();
	Field->PrimaryStruct = nullptr;
	Field->EditorData = nullptr;
#endif
}
