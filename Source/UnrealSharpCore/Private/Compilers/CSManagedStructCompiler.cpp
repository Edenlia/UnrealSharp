#include "Compilers/CSManagedStructCompiler.h"
#include "CSManager.h"
#include "ReflectionData/CSStructReflectionData.h"
#include "Types/CSScriptStruct.h"
#include "Factories/CSPropertyFactory.h"
#include "UnrealSharpUtils.h"

#if WITH_EDITOR
#include "Engine/DataTable.h"
#include "UObject/UObjectIterator.h"
#include "UserDefinedStructure/UserDefinedStructEditorData.h"

namespace
{
	// Mirrors FStructureEditorUtils::BroadcastPreChange for managed structs: tables must serialize their rows
	// with the old layout before the struct is relinked. The hot reload's BroadcastPostChange restores them.
	void CleanDataTablesBeforeStructChange(const UScriptStruct* Struct)
	{
		if (Struct->GetStructureSize() == 0)
		{
			return;
		}

		for (TObjectIterator<UDataTable> It; It; ++It)
		{
			UDataTable* DataTable = *It;
			if (DataTable->RowStruct == Struct)
			{
				DataTable->CleanBeforeStructChange();
			}
		}
	}
}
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
	CleanDataTablesBeforeStructChange(Struct);
	Struct->PrepareForRecompile();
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
