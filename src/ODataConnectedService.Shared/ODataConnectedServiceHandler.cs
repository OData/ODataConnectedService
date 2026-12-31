//---------------------------------------------------------------------------------
// <copyright file="ODataConnectedServiceHandler.cs" company=".NET Foundation">
//      Copyright (c) .NET Foundation and Contributors. All rights reserved. 
//      See License.txt in the project root for license information.
// </copyright>
//---------------------------------------------------------------------------------

using System;
using System.Data.Services.Design;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.OData.CodeGen;
using Microsoft.OData.CodeGen.CodeGeneration;
using Microsoft.OData.CodeGen.Models;
using Microsoft.OData.ConnectedService.Common;
using Microsoft.OData.ConnectedService.Threading;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ConnectedServices;
using Microsoft.VisualStudio.Shell.Interop;
using ODataConnectedService.Shared;

namespace Microsoft.OData.ConnectedService
{
    [ConnectedServiceHandlerExport(Microsoft.OData.CodeGen.Common.Constants.ProviderId, AppliesTo = "VB | CSharp | Web")]
    internal class ODataConnectedServiceHandler : ConnectedServiceHandler
    {
        private readonly ICodeGenDescriptorFactory codeGenDescriptorFactory;
        public ODataConnectedServiceHandler() : this(new CodeGenDescriptorFactory()) { }

        public ODataConnectedServiceHandler(ICodeGenDescriptorFactory codeGenDescriptorFactory)
            : base()
        {
            this.codeGenDescriptorFactory = codeGenDescriptorFactory;
        }


        public override async Task<AddServiceInstanceResult> AddServiceInstanceAsync(ConnectedServiceHandlerContext context, CancellationToken ct)
        {
            var codeGenDescriptor = await SaveServiceInstanceAsync(context).ConfigureAwait(false);
            var result = new AddServiceInstanceResult(
                context.ServiceInstance.Name,
                new Uri(codeGenDescriptor.ClientDocUri));
            return result;
        }

        public override async Task<UpdateServiceInstanceResult> UpdateServiceInstanceAsync(ConnectedServiceHandlerContext context, CancellationToken ct)
        {
            await SaveServiceInstanceAsync(context).ConfigureAwait(false);
            return new UpdateServiceInstanceResult();
        }

        private async Task<BaseCodeGenDescriptor> SaveServiceInstanceAsync(ConnectedServiceHandlerContext context)
        {
            Project project = ProjectHelper.GetProjectFromHierarchy(context.ProjectHierarchy);
            var serviceInstance = (ODataConnectedServiceInstance)context.ServiceInstance;
            var codeGenDescriptor = await GenerateCodeAsync(serviceInstance.ServiceConfig.Endpoint, serviceInstance.ServiceConfig.EdmxVersion, context, project).ConfigureAwait(false);
            context.SetExtendedDesignerData(CreatePersistedServiceConfiguration(serviceInstance.ServiceConfig));
            return codeGenDescriptor;
        }

        private static ServiceConfiguration CreatePersistedServiceConfiguration(ServiceConfiguration serviceConfiguration)
        {
            if (serviceConfiguration.CustomHttpHeaders == null
                && serviceConfiguration.WebProxyNetworkCredentialsUsername == null
                && serviceConfiguration.WebProxyNetworkCredentialsPassword == null
                && !serviceConfiguration.StoreCustomHttpHeaders
                && !serviceConfiguration.StoreWebProxyNetworkCredentials)
            {
                return serviceConfiguration;
            }

            var persistedServiceConfiguration = serviceConfiguration is ServiceConfigurationV4
                ? new ServiceConfigurationV4()
                : new ServiceConfiguration();

            persistedServiceConfiguration.CopyPropertiesFrom(serviceConfiguration);
            persistedServiceConfiguration.CustomHttpHeaders = null;
            persistedServiceConfiguration.WebProxyNetworkCredentialsUsername = null;
            persistedServiceConfiguration.WebProxyNetworkCredentialsPassword = null;
            persistedServiceConfiguration.StoreCustomHttpHeaders = false;
            persistedServiceConfiguration.StoreWebProxyNetworkCredentials = false;

            return persistedServiceConfiguration;
        }

        private async Task<BaseCodeGenDescriptor> GenerateCodeAsync(string metadataUri, Version edmxVersion, ConnectedServiceHandlerContext context, Project project)
        {
            string outputDirectory = "";
            if (context.HandlerHelper != null)
            {
                string serviceReferenceFolderName = context.HandlerHelper.GetServiceArtifactsRootFolder();

                outputDirectory = Path.Combine(
                    project.GetFullPath(),
                    serviceReferenceFolderName,
                    context.ServiceInstance.Name);
            }

            LanguageOption languageOption;
            if (project != null)
            {
                languageOption = project.GetLanguageOption();
            }
            else 
            {
                languageOption = LanguageOption.GenerateCSharpCode;
            }

            var vsThreadHelper = new ConnectedServiceThreadHelper();

            BaseCodeGenDescriptor codeGenDescriptor = codeGenDescriptorFactory.Create(edmxVersion, new ConnectedServiceFileHandler(context, project, vsThreadHelper), new ConnectedServiceMessageLogger(context), new ConnectedServicePackageInstaller(context, project, new ConnectedServiceMessageLogger(context)));
            await codeGenDescriptor.AddNugetPackagesAsync().ConfigureAwait(false);
            var serviceConfiguration = ((ODataConnectedServiceInstance)context.ServiceInstance).ServiceConfig;
            await RunInProjectBatchAsync(serviceConfiguration.GenerateMultipleFiles ? context.ProjectHierarchy : null, vsThreadHelper, () => codeGenDescriptor.AddGeneratedClientCodeAsync(metadataUri, outputDirectory, (Microsoft.OData.CodeGen.Common.LanguageOption)languageOption, serviceConfiguration)).ConfigureAwait(false);
            return codeGenDescriptor;
        }

        internal static async Task RunInProjectBatchAsync(IVsHierarchy hierarchy, IThreadHelper threadHelper, Func<Task> action)
        {
            if (hierarchy == null)
            {
                await action().ConfigureAwait(false);
                return;
            }

            var buildSystem = await threadHelper.RunInUiThreadAsync(() =>
            {
                var projectBuildSystem = hierarchy as IVsProjectBuildSystem;
                if (projectBuildSystem != null)
                {
                    ErrorHandler.ThrowOnFailure(projectBuildSystem.StartBatchEdit());
                }
                return projectBuildSystem;
            }).ConfigureAwait(false);

            Exception generationException = null;
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                generationException = exception;
                throw;
            }
            finally
            {
                if (buildSystem != null)
                {
                    try
                    {
                        ErrorHandler.ThrowOnFailure(await threadHelper.RunInUiThreadAsync(buildSystem.EndBatchEdit).ConfigureAwait(false));
                    }
                    catch (Exception cleanupException) when (generationException != null)
                    {
                        throw new AggregateException(generationException, cleanupException);
                    }
                }
            }
        }
    }
}