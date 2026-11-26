#pragma once

#include "SourceCodeNavigation.h"

class FCSSourceCodeNavigation : public ISourceCodeNavigationHandler
{
public:
	static bool OpenClass(const UClass* Class);
	static bool OpenProperty(const UClass* Class, const FString& PropertyName);

	virtual bool CanNavigateToClass(const UClass* Class) override;
	virtual bool NavigateToClass(const UClass* Class) override;

private:
	static bool OpenDeclaration(const UClass* Class, const TCHAR* PropertyName);
};
